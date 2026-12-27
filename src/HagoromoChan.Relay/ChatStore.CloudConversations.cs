using HagoromoChan.Contracts;
using Microsoft.Data.Sqlite;

namespace HagoromoChan.Relay;

public sealed partial class ChatStore
{
    // External history deliberately shares no message/outbox/request ID or
    // membership table with Dot. An empty imported conversation has a real
    // thread UUID but must not manufacture a root message or a Dot delivery.
    private void InitializeCloudConversations()
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS cloud_conversations (
                thread_id TEXT PRIMARY KEY NOT NULL,
                provider TEXT NOT NULL,
                account_scope TEXT NOT NULL,
                conversation_id TEXT NOT NULL,
                kind TEXT NOT NULL CHECK(kind IN ('chat','work')),
                title TEXT,
                project_known INTEGER NOT NULL CHECK(project_known IN (0,1)),
                project_id TEXT,
                project_name TEXT,
                source_updated_ticks INTEGER NOT NULL,
                latest_message_ticks INTEGER,
                latest_excerpt TEXT,
                UNIQUE(provider,account_scope,conversation_id)
            );
            CREATE TABLE IF NOT EXISTS cloud_title_evidence (
                thread_id TEXT PRIMARY KEY NOT NULL REFERENCES cloud_conversations(thread_id),
                source_updated_ticks INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cloud_title_comparison (
                thread_id TEXT PRIMARY KEY NOT NULL REFERENCES cloud_conversations(thread_id),
                list_updated_ticks INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cloud_title_match (
                thread_id TEXT PRIMARY KEY NOT NULL REFERENCES cloud_conversations(thread_id),
                title TEXT NOT NULL,
                title_updated_ticks INTEGER NOT NULL,
                list_updated_ticks INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cloud_project_name_evidence (
                provider TEXT NOT NULL,
                account_scope TEXT NOT NULL,
                project_id TEXT NOT NULL,
                project_name TEXT NOT NULL,
                source_updated_ticks INTEGER NOT NULL,
                PRIMARY KEY(provider,account_scope,project_id)
            );
            CREATE INDEX IF NOT EXISTS cloud_conversations_scope
                ON cloud_conversations(provider,account_scope,latest_message_ticks,thread_id);
            CREATE TABLE IF NOT EXISTS cloud_history (
                message_id TEXT PRIMARY KEY NOT NULL,
                thread_id TEXT NOT NULL REFERENCES cloud_conversations(thread_id),
                source_message_id TEXT NOT NULL,
                role TEXT NOT NULL CHECK(role IN ('user','assistant')),
                body TEXT NOT NULL,
                created_ticks INTEGER NOT NULL,
                source_updated_ticks INTEGER NOT NULL,
                source_order INTEGER,
                UNIQUE(thread_id,source_message_id)
            );
            CREATE INDEX IF NOT EXISTS cloud_history_order
                ON cloud_history(thread_id,created_ticks,source_order,source_message_id);
            """;
        cmd.ExecuteNonQuery();
        InitializeCloudHistoryEvidence();
        InitializeCloudObservationTables();
    }

    // Legacy candidates read cloud_history as complete/final. Never put an
    // omitted or unresolved record in that table; retain separate evidence.
    private void InitializeCloudHistoryEvidence()
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS cloud_history_evidence (
                message_id TEXT PRIMARY KEY NOT NULL,
                thread_id TEXT NOT NULL REFERENCES cloud_conversations(thread_id),
                source_message_id TEXT NOT NULL,
                role TEXT NOT NULL CHECK(role IN ('user','assistant')),
                body TEXT NOT NULL,
                created_ticks INTEGER NOT NULL,
                source_updated_ticks INTEGER NOT NULL,
                source_order INTEGER,
                body_complete INTEGER NOT NULL CHECK(body_complete IN (0,1)),
                final_assistant_answer INTEGER NOT NULL CHECK(final_assistant_answer IN (0,1)),
                finality_known INTEGER CHECK(finality_known IN (0,1)),
                unread_candidate INTEGER NOT NULL CHECK(unread_candidate IN (0,1)),
                body_preview TEXT,
                UNIQUE(thread_id,source_message_id)
            );
            CREATE INDEX IF NOT EXISTS cloud_history_evidence_order
                ON cloud_history_evidence(thread_id,created_ticks,source_order,source_message_id);
            CREATE VIEW IF NOT EXISTS cloud_history_display AS
            SELECT h.message_id,h.thread_id,h.source_message_id,h.role,h.body,
                h.created_ticks,h.source_updated_ticks,h.source_order,1 AS body_complete,
                CASE WHEN h.role='assistant' THEN 1 ELSE 0 END AS final_assistant_answer,
                NULL AS finality_known,0 AS unread_candidate,NULL AS body_preview
            FROM cloud_history h
            WHERE NOT EXISTS (SELECT 1 FROM cloud_history_evidence e
                WHERE e.thread_id=h.thread_id AND e.source_message_id=h.source_message_id
                    AND e.source_updated_ticks>h.source_updated_ticks)
            UNION ALL
            SELECT e.message_id,e.thread_id,e.source_message_id,e.role,e.body,
                e.created_ticks,e.source_updated_ticks,e.source_order,e.body_complete,
                e.final_assistant_answer,e.finality_known,e.unread_candidate,e.body_preview
            FROM cloud_history_evidence e
            WHERE NOT EXISTS (SELECT 1 FROM cloud_history h
                WHERE h.thread_id=e.thread_id AND h.source_message_id=e.source_message_id
                    AND h.source_updated_ticks>=e.source_updated_ticks);
            """;
        cmd.ExecuteNonQuery();
    }

    private static string RequireCloudKey(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 ||
            value.Any(char.IsControl) || value != value.Trim())
            throw new ValidationException(label + " is invalid.");
        return value;
    }

    private static void ValidateCloudIdentity(CloudConversationIdentity? identity)
    {
        if (identity is null || identity.Provider != "chatgpt")
            throw new ValidationException("Unknown cloud conversation provider.");
        RequireCloudKey(identity.AccountScope, "Account scope");
        RequireCloudKey(identity.ConversationId, "Conversation ID");
    }

    private static string? ValidateCloudLabel(string? value, string label, int max = 4096)
    {
        if (value is null) return null;
        if (string.IsNullOrWhiteSpace(value) || value.Length > max || value.Any(char.IsControl))
            throw new ValidationException(label + " is invalid.");
        return value;
    }

    private static void ValidateCloudMetadata(CloudConversationMetadata metadata)
    {
        ValidateCloudIdentity(metadata.Identity);
        if (metadata.Kind is not ("chat" or "work"))
            throw new ValidationException("Unknown cloud conversation kind.");
        ValidateCloudLabel(metadata.Title, "Conversation title");
        if (metadata.TitleSourceUpdatedAt.HasValue && metadata.Title is null)
            throw new ValidationException("Title evidence requires a title.");
        if (metadata.TitleVerifiedForListUpdatedAt is { } verified &&
            (metadata.Title is null || metadata.TitleSourceUpdatedAt is not { } observed ||
             observed < metadata.SourceUpdatedAt || verified != metadata.SourceUpdatedAt))
            throw new ValidationException("Independent title verification is not bound to the requested list revision.");
        if (metadata.ProjectId is not null) RequireCloudKey(metadata.ProjectId, "Project ID");
        ValidateCloudLabel(metadata.ProjectName, "Project name");
        if ((!metadata.ProjectKnown && (metadata.ProjectId is not null || metadata.ProjectName is not null)) ||
            (metadata.ProjectId is null && metadata.ProjectName is not null) ||
            (metadata.ProjectNameUpdatedAt.HasValue && metadata.ProjectName is null))
            throw new ValidationException("Project metadata is inconsistent.");
        ValidateCloudLabel(metadata.LatestExcerpt, "Conversation excerpt");
        if (metadata.LatestMessageAt is null && metadata.LatestExcerpt is not null)
            throw new ValidationException("Excerpt does not identify a verified latest message.");
    }

    private static DateTimeOffset CloudTime(long ticks) => new(ticks, TimeSpan.Zero);
    private static object CloudDb(string? value) => (object?)value ?? DBNull.Value;
    private static object CloudDb(DateTimeOffset? value) => (object?)value?.UtcTicks ?? DBNull.Value;
    private static string? CloudString(SqliteDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.GetString(ordinal);

    // The independent project source version can advance without changing
    // any conversation revision. Joining the scoped evidence also keeps the
    // name consistent across all observed conversations of that project.
    private const string CloudThreadColumns = """
        thread_id, provider, account_scope, conversation_id, kind, title, project_known,
        project_id, COALESCE((SELECT p.project_name FROM cloud_project_name_evidence p
            WHERE p.provider=cloud_conversations.provider AND p.account_scope=cloud_conversations.account_scope
            AND p.project_id=cloud_conversations.project_id), project_name),
        source_updated_ticks, latest_message_ticks, latest_excerpt,
        (SELECT p.source_updated_ticks FROM cloud_project_name_evidence p
            WHERE p.provider=cloud_conversations.provider AND p.account_scope=cloud_conversations.account_scope
            AND p.project_id=cloud_conversations.project_id),
        (SELECT te.source_updated_ticks FROM cloud_title_evidence te
            WHERE te.thread_id=cloud_conversations.thread_id),
        (SELECT tc.list_updated_ticks FROM cloud_title_comparison tc
            WHERE tc.thread_id=cloud_conversations.thread_id),
        (SELECT tm.list_updated_ticks FROM cloud_title_match tm
            JOIN cloud_title_evidence te ON te.thread_id=tm.thread_id
            JOIN cloud_title_comparison tc ON tc.thread_id=tm.thread_id
            WHERE tm.thread_id=cloud_conversations.thread_id
            AND tm.title=cloud_conversations.title AND tm.title_updated_ticks=te.source_updated_ticks
            AND tm.list_updated_ticks=tc.list_updated_ticks)
        """;

    private static CloudConversationThread ReadCloudThread(SqliteDataReader row) => new(
        row.GetString(0), new(new(row.GetString(1), row.GetString(2), row.GetString(3)),
            row.GetString(4), CloudString(row, 5), row.GetInt64(6) != 0,
            CloudString(row, 7), CloudString(row, 8), CloudTime(row.GetInt64(9)),
            row.IsDBNull(10) ? null : CloudTime(row.GetInt64(10)), CloudString(row, 11),
            row.IsDBNull(12) ? null : CloudTime(row.GetInt64(12)),
            row.IsDBNull(13) ? null : CloudTime(row.GetInt64(13)),
            row.IsDBNull(14) ? null : CloudTime(row.GetInt64(14)),
            row.IsDBNull(15) ? null : CloudTime(row.GetInt64(15))));

    private static void BindCloudIdentity(SqliteCommand cmd, CloudConversationIdentity identity)
    {
        cmd.Parameters.AddWithValue("$provider", identity.Provider);
        cmd.Parameters.AddWithValue("$scope", identity.AccountScope);
        cmd.Parameters.AddWithValue("$remote", identity.ConversationId);
    }

    private CloudConversationThread? FindCloudThread(CloudConversationIdentity identity, SqliteTransaction tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT " + CloudThreadColumns +
            " FROM cloud_conversations WHERE provider=$provider AND account_scope=$scope AND conversation_id=$remote";
        BindCloudIdentity(cmd, identity);
        using var row = cmd.ExecuteReader();
        return row.Read() ? ReadCloudThread(row) : null;
    }

    private CloudConversationMetadata ObserveProjectName(CloudConversationMetadata item, SqliteTransaction tx)
    {
        if (!item.ProjectKnown || item.ProjectId is null) return item;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$provider", item.Identity.Provider);
        cmd.Parameters.AddWithValue("$scope", item.Identity.AccountScope);
        cmd.Parameters.AddWithValue("$project", item.ProjectId);
        cmd.CommandText = """
            SELECT project_name,source_updated_ticks FROM cloud_project_name_evidence
            WHERE provider=$provider AND account_scope=$scope AND project_id=$project
            """;
        string? currentName = null;
        DateTimeOffset? currentRevision = null;
        using (var row = cmd.ExecuteReader())
            if (row.Read()) { currentName = row.GetString(0); currentRevision = CloudTime(row.GetInt64(1)); }
        if (item.ProjectNameUpdatedAt is { } revision)
        {
            if (currentRevision == revision && currentName != item.ProjectName)
                throw new ConflictException("Conflicting project name at the same project revision.");
            if (!currentRevision.HasValue || revision > currentRevision.Value)
            {
                cmd.CommandText = """
                    INSERT INTO cloud_project_name_evidence(provider,account_scope,project_id,project_name,source_updated_ticks)
                    VALUES($provider,$scope,$project,$name,$revision)
                    ON CONFLICT(provider,account_scope,project_id) DO UPDATE SET
                        project_name=excluded.project_name,source_updated_ticks=excluded.source_updated_ticks
                    """;
                cmd.Parameters.AddWithValue("$name", item.ProjectName!);
                cmd.Parameters.AddWithValue("$revision", revision.UtcTicks);
                cmd.ExecuteNonQuery();
                currentName = item.ProjectName;
                currentRevision = revision;
            }
        }
        return currentRevision.HasValue
            ? item with { ProjectName = currentName, ProjectNameUpdatedAt = currentRevision }
            : item;
    }

    // Same identity joins the same SSP thread even after a reconnect, project
    // move, rename or kind update. Metadata-only registration is idempotent.
    public CloudConversationThread UpsertCloudConversation(CloudConversationMetadata metadata, bool queueRefreshOnChange = false)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ValidateCloudMetadata(metadata);
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var old = FindCloudThread(metadata.Identity, tx);
            metadata = ObserveProjectName(metadata, tx);
            if (old is not null &&
                metadata.SourceUpdatedAt < old.Metadata.SourceUpdatedAt)
            {
                // The legacy reader could promote the title timestamp to the
                // entire row. Do not roll back a possibly genuine newer list,
                // project membership or history watermark, but retain the
                // independent title observation and its real comparison list.
                ObserveIndependentTitleOnOlderList(old, metadata, tx);
                SaveCloudTitleMatch(old.ThreadId, metadata, tx);
                // Independent project evidence may still have updated the
                // old current membership. Never apply stale conversation data.
                var unchanged = FindCloudThread(metadata.Identity, tx)!;
                tx.Commit();
                return unchanged;
            }

            var next = metadata;
            if (old is not null)
            {
                var before = old.Metadata;
                // A title/project lookup can fail independently. Unknown
                // values do not erase confirmed metadata. Explicit project
                // absence (known=true with null ID) is authoritative.
                next = next with
                {
                    Title = next.Title ?? before.Title,
                    TitleSourceUpdatedAt = next.Title is null && before.Title is not null
                        ? before.TitleSourceUpdatedAt ?? (before.SourceUpdatedAt != next.SourceUpdatedAt ? before.SourceUpdatedAt : null)
                        : next.TitleSourceUpdatedAt,
                    ProjectKnown = next.ProjectKnown || before.ProjectKnown,
                    ProjectId = next.ProjectKnown ? next.ProjectId : before.ProjectId,
                    ProjectName = !next.ProjectKnown ? before.ProjectName :
                        next.ProjectId is not null && next.ProjectId == before.ProjectId
                            ? next.ProjectName ?? before.ProjectName : next.ProjectName,
                    ProjectNameUpdatedAt = !next.ProjectKnown ? before.ProjectNameUpdatedAt :
                        next.ProjectId is not null && next.ProjectId == before.ProjectId
                            ? next.ProjectNameUpdatedAt ?? before.ProjectNameUpdatedAt : next.ProjectNameUpdatedAt
                };

                // A provisional title is display-only evidence. Compare title
                // observations independently; do not overwrite a newer
                // title with older evidence or an equal provisional conflict.
                if (metadata.Title is not null && before.Title is not null &&
                    (metadata.TitleVersionUnverified || before.TitleVersionUnverified))
                {
                    var priorTitleRevision = before.TitleSourceUpdatedAt ?? before.SourceUpdatedAt;
                    var incomingTitleRevision = metadata.TitleSourceUpdatedAt ?? metadata.SourceUpdatedAt;
                    if (incomingTitleRevision < priorTitleRevision ||
                        (incomingTitleRevision == priorTitleRevision && metadata.TitleVersionUnverified))
                        next = next with
                        {
                            Title = before.Title,
                            TitleSourceUpdatedAt = before.TitleSourceUpdatedAt ??
                                (before.SourceUpdatedAt != next.SourceUpdatedAt ? before.SourceUpdatedAt : null)
                        };
                }

                // The provider's modification time is not a message time;
                // older pages and renames must never shift sort order.
                if (before.LatestMessageAt is { } previous &&
                    (!next.LatestMessageAt.HasValue || next.LatestMessageAt.Value < previous))
                    next = next with { LatestMessageAt = previous, LatestExcerpt = before.LatestExcerpt };
                else if (next.LatestMessageAt.HasValue && next.LatestMessageAt == before.LatestMessageAt)
                    next = next with { LatestExcerpt = next.LatestExcerpt ?? before.LatestExcerpt };

                // Equal remote metadata version cannot overwrite a
                // confirmed different title or project with a late result.
                if (next.SourceUpdatedAt == before.SourceUpdatedAt)
                {
                    if (!before.TitleVersionUnverified && !metadata.TitleVersionUnverified &&
                        before.Title is not null && metadata.Title is not null && metadata.Title != before.Title)
                        throw new ConflictException("Conflicting cloud title at the same source revision.");
                    if (before.ProjectKnown && metadata.ProjectKnown && before.ProjectId != metadata.ProjectId)
                        throw new ConflictException("Conflicting cloud project at the same source revision.");
                    if (before.Kind != metadata.Kind)
                        throw new ConflictException("Conflicting cloud conversation kind at the same source revision.");
                    if (before.ProjectName is not null && metadata.ProjectName is not null &&
                        before.ProjectId == metadata.ProjectId && before.ProjectName != metadata.ProjectName &&
                        !metadata.ProjectNameUpdatedAt.HasValue)
                        throw new ConflictException("Conflicting project name at the same source revision.");
                }
            }

            var id = old?.ThreadId ?? Guid.NewGuid().ToString("D");
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO cloud_conversations(
                    thread_id,provider,account_scope,conversation_id,kind,title,project_known,
                    project_id,project_name,source_updated_ticks,latest_message_ticks,latest_excerpt)
                VALUES($id,$provider,$scope,$remote,$kind,$title,$known,$project,$name,$updated,$latest,$excerpt)
                ON CONFLICT(provider,account_scope,conversation_id) DO UPDATE SET
                    kind=excluded.kind,title=excluded.title,project_known=excluded.project_known,
                    project_id=excluded.project_id,project_name=excluded.project_name,
                    source_updated_ticks=excluded.source_updated_ticks,
                    latest_message_ticks=excluded.latest_message_ticks,latest_excerpt=excluded.latest_excerpt
                """;
            BindCloudIdentity(cmd, next.Identity);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$kind", next.Kind);
            cmd.Parameters.AddWithValue("$title", CloudDb(next.Title));
            cmd.Parameters.AddWithValue("$known", next.ProjectKnown ? 1 : 0);
            cmd.Parameters.AddWithValue("$project", CloudDb(next.ProjectId));
            cmd.Parameters.AddWithValue("$name", CloudDb(next.ProjectName));
            cmd.Parameters.AddWithValue("$updated", next.SourceUpdatedAt.UtcTicks);
            cmd.Parameters.AddWithValue("$latest", CloudDb(next.LatestMessageAt));
            cmd.Parameters.AddWithValue("$excerpt", CloudDb(next.LatestExcerpt));
            cmd.ExecuteNonQuery();
            // A fully accepted list observation supersedes the comparison
            // baseline. This does not certify a title from a different version.
            SaveCloudTitleEvidence(id, next.TitleSourceUpdatedAt,
                next.Title is null ? null : next.SourceUpdatedAt, tx);
            SaveCloudTitleMatch(id, metadata, tx);
            if (queueRefreshOnChange && old is not null && next.SourceUpdatedAt > old.Metadata.SourceUpdatedAt)
                QueueCloudHistoryRefresh(id, next.SourceUpdatedAt, tx);
            var saved = FindCloudThread(next.Identity, tx)!;
            tx.Commit();
            return saved;
        }
    }

    // A match is evidence for the exact displayed name and both source
    // revisions, not a replacement timestamp. A delayed or rejected incoming
    // title must not certify the name retained in the current row.
    private void SaveCloudTitleMatch(string id, CloudConversationMetadata incoming, SqliteTransaction tx)
    {
        if (incoming.TitleVerifiedForListUpdatedAt is not { } listRevision ||
            incoming.TitleSourceUpdatedAt is not { } titleRevision || incoming.Title is not { } title) return;
        var current = FindCloudThread(incoming.Identity, tx)!.Metadata;
        if (!StringComparer.Ordinal.Equals(current.Title, title) ||
            current.TitleSourceUpdatedAt != titleRevision ||
            (current.TitleComparisonUpdatedAt ?? current.SourceUpdatedAt) != listRevision) return;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO cloud_title_match(thread_id,title,title_updated_ticks,list_updated_ticks)
            VALUES($id,$title,$titleRevision,$listRevision)
            ON CONFLICT(thread_id) DO UPDATE SET title=excluded.title,
                title_updated_ticks=excluded.title_updated_ticks,list_updated_ticks=excluded.list_updated_ticks
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$titleRevision", titleRevision.UtcTicks);
        cmd.Parameters.AddWithValue("$listRevision", listRevision.UtcTicks);
        cmd.ExecuteNonQuery();
    }

    private void ObserveIndependentTitleOnOlderList(CloudConversationThread old,
        CloudConversationMetadata incoming, SqliteTransaction tx)
    {
        var before = old.Metadata;
        if (before.Kind != incoming.Kind || incoming.Title is not { } title ||
            incoming.TitleSourceUpdatedAt is not { } titleRevision) return;
        var previousTitleRevision = before.TitleSourceUpdatedAt ?? before.SourceUpdatedAt;
        var comparison = before.TitleComparisonUpdatedAt;
        // Never erase a newer title or replace conflicting equal-version
        // evidence. A delayed outdated list must not reopen a genuinely
        // checked title; an unrecorded comparison indicates pre-fix cache.
        if (before.Title is not null &&
            (titleRevision < previousTitleRevision ||
             titleRevision == previousTitleRevision &&
             (!StringComparer.Ordinal.Equals(before.Title, title) ||
              comparison is { } known && incoming.SourceUpdatedAt <= known))) return;
        var comparisonRevision = comparison is { } previous && previous > incoming.SourceUpdatedAt
            ? previous : incoming.SourceUpdatedAt;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE cloud_conversations SET title=$title WHERE thread_id=$id;";
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$id", old.ThreadId);
        cmd.ExecuteNonQuery();
        SaveCloudTitleEvidence(old.ThreadId, titleRevision, comparisonRevision, tx);
    }

    private void SaveCloudTitleEvidence(string id, DateTimeOffset? titleRevision,
        DateTimeOffset? comparisonRevision, SqliteTransaction tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", id);
        if (titleRevision is { } observed)
        {
            cmd.CommandText = """
                INSERT INTO cloud_title_evidence(thread_id,source_updated_ticks)
                VALUES($id,$revision)
                ON CONFLICT(thread_id) DO UPDATE SET source_updated_ticks=excluded.source_updated_ticks
                """;
            cmd.Parameters.AddWithValue("$revision", observed.UtcTicks);
        }
        else cmd.CommandText = "DELETE FROM cloud_title_evidence WHERE thread_id=$id";
        cmd.ExecuteNonQuery();
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$id", id);
        if (comparisonRevision is { } comparison)
        {
            cmd.CommandText = """
                INSERT INTO cloud_title_comparison(thread_id,list_updated_ticks) VALUES($id,$comparison)
                ON CONFLICT(thread_id) DO UPDATE SET list_updated_ticks=excluded.list_updated_ticks
                """;
            cmd.Parameters.AddWithValue("$comparison", comparison.UtcTicks);
        }
        else cmd.CommandText = "DELETE FROM cloud_title_comparison WHERE thread_id=$id";
        cmd.ExecuteNonQuery();
    }

    public CloudConversationThread[] ListCloudConversations(string provider, string accountScope)
    {
        ValidateCloudIdentity(new(provider, accountScope, "catalog"));
        lock (gate)
        {
            ThrowIfDisposed();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT " + CloudThreadColumns +
                " FROM cloud_conversations WHERE provider=$provider AND account_scope=$scope" +
                " ORDER BY latest_message_ticks, thread_id";
            cmd.Parameters.AddWithValue("$provider", provider);
            cmd.Parameters.AddWithValue("$scope", accountScope);
            using var row = cmd.ExecuteReader();
            var result = new List<CloudConversationThread>();
            while (row.Read()) result.Add(ReadCloudThread(row));
            return result.ToArray();
        }
    }

    internal static void ValidateCloudHistory(CloudHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        RequireCloudKey(entry.SourceMessageId, "Source message ID");
        if (entry.Role is not ("user" or "assistant") ||
            entry.Text is null || entry.Text.Length > ConversationTextLimits.ExtendedHttpRequestBytes ||
            (!entry.BodyComplete && entry.Text.Length != 0) ||
            (entry.BodyComplete && entry.BodyPreview is not null) ||
            entry.BodyPreview is { Length: > ConversationTextLimits.ExtendedHttpRequestBytes } ||
            (entry.Role == "user" && (entry.FinalAssistantAnswer || entry.FinalityKnown.HasValue)) ||
            (entry.Role == "assistant" && (entry.FinalAssistantAnswer ? entry.FinalityKnown == false : entry.FinalityKnown is null)) ||
            entry.SourceUpdatedAt < entry.CreatedAt || entry.SourceOrder is < 0)
            throw new ValidationException("Cloud history item has an invalid evidence state.");
    }

    private const string CloudMessageColumns = """
        message_id,thread_id,source_message_id,role,body,created_ticks,source_updated_ticks,source_order,
        body_complete,final_assistant_answer,finality_known,unread_candidate,body_preview
        """;
    private static CloudCachedMessage ReadCloudMessage(SqliteDataReader row) => new(
        row.GetString(0), row.GetString(1), new(row.GetString(2), row.GetString(3),
            row.GetString(4), CloudTime(row.GetInt64(5)), CloudTime(row.GetInt64(6)),
            row.IsDBNull(7) ? null : row.GetInt64(7), row.GetInt32(8) == 1,
            row.GetInt32(9) == 1, row.IsDBNull(10) ? null : row.GetInt32(10) == 1, CloudString(row, 12)));

    private static CloudHistoryEntry CanonicalEvidence(CloudHistoryEntry item) =>
        item.FinalAssistantAnswer ? item with { FinalityKnown = null } : item;

    private static CloudHistoryEntry MergeSameRevision(CloudHistoryEntry previous, CloudHistoryEntry item)
    {
        if (previous.BodyComplete && item.BodyComplete && previous.Text != item.Text ||
            previous.SourceOrder.HasValue && item.SourceOrder.HasValue && previous.SourceOrder != item.SourceOrder)
            throw new ConflictException("Cloud message evidence conflicts at the same revision.");
        bool Known(CloudHistoryEntry value) => value.Role == "user" ||
            value.FinalAssistantAnswer || value.FinalityKnown == true;
        if (Known(previous) && Known(item) && previous.FinalAssistantAnswer != item.FinalAssistantAnswer)
            throw new ConflictException("Cloud message finality conflicts at the same revision.");
        string? preview = null;
        if (!previous.BodyComplete && !item.BodyComplete)
        {
            preview = item.BodyPreview ?? previous.BodyPreview;
            if (previous.BodyPreview is { } oldPreview && item.BodyPreview is { } newPreview)
            {
                // Both values were provided as previews. Keep an actual longer
                // prefix only; never synthesize an omitted suffix or combine fragments.
                if (oldPreview.StartsWith(newPreview, StringComparison.Ordinal)) preview = oldPreview;
                else if (!newPreview.StartsWith(oldPreview, StringComparison.Ordinal))
                    throw new ConflictException("Cloud message previews conflict at the same revision.");
            }
        }
        // Re-observing an omitted body or an unknown finality is not evidence
        // that a previously confirmed field at this same revision changed.
        return item with
        {
            Text = previous.BodyComplete ? previous.Text : item.Text,
            BodyPreview = preview,
            BodyComplete = previous.BodyComplete || item.BodyComplete,
            SourceOrder = previous.SourceOrder ?? item.SourceOrder,
            FinalAssistantAnswer = Known(previous) ? previous.FinalAssistantAnswer : item.FinalAssistantAnswer,
            FinalityKnown = Known(previous) ? previous.FinalityKnown : item.FinalityKnown
        };
    }

    // Atomically apply all identified rows in an authorized page. An explicit
    // omitted body is not a missing row or proof of a complete body.
    // The reader controls remote cursors; this is the persisted local cache.
    public CloudHistoryCacheReceipt ApplyCloudHistory(
        CloudConversationIdentity identity, IReadOnlyList<CloudHistoryEntry> entries) =>
        ApplyCloudHistoryCore(identity, entries, null, null);

    public CloudHistoryCacheReceipt ApplyObservedCloudHistory(CloudConversationIdentity identity,
        IReadOnlyList<CloudHistoryEntry> entries, bool latest, string? nextOlderCursor, bool clearGap = false) =>
        ApplyCloudHistoryCore(identity, entries, latest, nextOlderCursor, clearGap: clearGap);

    // Store only identified records, without moving any verified boundary,
    // refreshing the observation waterline, creating unread, or consuming work.
    internal CloudHistoryCacheReceipt ApplyPartialCloudHistory(CloudConversationIdentity identity,
        IReadOnlyList<CloudHistoryEntry> entries) =>
        ApplyCloudHistoryCore(identity, entries, null, null, partialPage: true);

    internal const int MaxCatchupEntries = 10_000;
    internal const long MaxCatchupChars = 16 * 1024 * 1024;

    // The coordinator must have verified a complete chain down to the fixed
    // observation boundary (or provider terminal), not just the newest page.
    internal CloudHistoryCacheReceipt ApplyCloudCatchup(CloudConversationIdentity identity,
        IReadOnlyList<CloudHistoryEntry> entries, string? cursor, Observation baseline,
        DateTimeOffset revision, IReadOnlyList<CloudHistoryEntry>? retainedOlder = null, bool clearGap = false) =>
        ApplyCloudHistoryCore(identity, entries, true, cursor, baseline, revision, retainedOlder, clearGap: clearGap);

    private CloudHistoryCacheReceipt ApplyCloudHistoryCore(CloudConversationIdentity identity,
        IReadOnlyList<CloudHistoryEntry> entries, bool? latest, string? nextOlderCursor,
        Observation? expected = null, DateTimeOffset? refreshRevision = null,
        IReadOnlyList<CloudHistoryEntry>? retainedOlder = null,
        bool partialPage = false, bool clearGap = false)
    {
        ValidateCloudIdentity(identity);
        if (nextOlderCursor is { Length: < 1 or > 8192 }) throw new ValidationException("Invalid saved cursor.");
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count > (expected is null ? 100 : MaxCatchupEntries) ||
            expected is not null && entries.Sum(e => (long)(e?.Text?.Length ?? 0) + (e?.BodyPreview?.Length ?? 0)) > MaxCatchupChars)
            throw new ValidationException("Cloud history page or catch-up is too large.");
        foreach (var item in entries) ValidateCloudHistory(item);
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var thread = FindCloudThread(identity, tx) ?? throw new KeyNotFoundException();
            var observation = latest == true ? ReadOrCreateObservation(thread, tx) : null;
            if (expected is not null && observation != expected)
                throw new ConflictException("Cloud observation changed during catch-up.");
            int added = 0, updated = 0, unchanged = 0;
            foreach (var supplied in entries)
            {
                var item = CanonicalEvidence(supplied);
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT " + CloudMessageColumns +
                    " FROM cloud_history_display WHERE thread_id=$thread AND source_message_id=$remote";
                cmd.Parameters.AddWithValue("$thread", thread.ThreadId);
                cmd.Parameters.AddWithValue("$remote", item.SourceMessageId);
                CloudCachedMessage? old;
                bool candidate = false;
                using (var row = cmd.ExecuteReader())
                {
                    old = row.Read() ? ReadCloudMessage(row) : null;
                    if (old is not null) candidate = row.GetInt32(11) == 1;
                }
                var deferred = ObserveCloudGapRow(thread.ThreadId, item.SourceMessageId,
                    partialPage && (old is null || candidate), latest.HasValue, tx);
                // A row first seen on a partial page receives an unread decision
                // only after an independently verified latest catch-up covers it.
                if (deferred && item.Role == "assistant" && observation?.IsNewer(item) == true)
                    candidate = true;
                if (old is not null)
                {
                    if (old.Entry.Role != item.Role || old.Entry.CreatedAt != item.CreatedAt)
                        throw new ConflictException("Cloud message identity conflicts.");
                    if (item.SourceUpdatedAt < old.Entry.SourceUpdatedAt) { unchanged++; continue; }
                    if (item.SourceUpdatedAt == old.Entry.SourceUpdatedAt)
                        item = CanonicalEvidence(MergeSameRevision(old.Entry, item));
                    if (old.Entry == item)
                    {
                        if (deferred && candidate)
                        {
                            if (item.HasCompleteFinalAnswer) AddCloudUnread(thread.ThreadId, old.MessageId, tx);
                            else
                            {
                                cmd.CommandText = "UPDATE cloud_history_evidence SET unread_candidate=1 WHERE thread_id=$thread AND source_message_id=$remote";
                                cmd.ExecuteNonQuery();
                            }
                        }
                        unchanged++;
                        continue;
                    }
                }
                else if (item.Role == "assistant" && observation?.IsNewer(item) == true)
                    candidate = true;

                var id = old?.MessageId ?? "cloud_" + Guid.NewGuid().ToString("N");
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$role", item.Role);
                cmd.Parameters.AddWithValue("$body", item.Text);
                cmd.Parameters.AddWithValue("$created", item.CreatedAt.UtcTicks);
                cmd.Parameters.AddWithValue("$updated", item.SourceUpdatedAt.UtcTicks);
                cmd.Parameters.AddWithValue("$order", (object?)item.SourceOrder ?? DBNull.Value);
                if (item.IsLegacyComplete)
                {
                    cmd.CommandText = """
                        INSERT INTO cloud_history(message_id,thread_id,source_message_id,role,body,
                            created_ticks,source_updated_ticks,source_order)
                        VALUES($id,$thread,$remote,$role,$body,$created,$updated,$order)
                        ON CONFLICT(thread_id,source_message_id) DO UPDATE SET
                            body=excluded.body,source_updated_ticks=excluded.source_updated_ticks,source_order=excluded.source_order;
                        DELETE FROM cloud_history_evidence WHERE thread_id=$thread AND source_message_id=$remote;
                        """;
                    cmd.ExecuteNonQuery();
                    if (!partialPage && candidate && item.HasCompleteFinalAnswer) AddCloudUnread(thread.ThreadId, id, tx);
                }
                else
                {
                    cmd.CommandText = """
                        INSERT INTO cloud_history_evidence(message_id,thread_id,source_message_id,role,body,
                            created_ticks,source_updated_ticks,source_order,body_complete,final_assistant_answer,
                            finality_known,unread_candidate,body_preview)
                        VALUES($id,$thread,$remote,$role,$body,$created,$updated,$order,$complete,$final,$known,$candidate,$preview)
                        ON CONFLICT(thread_id,source_message_id) DO UPDATE SET body=excluded.body,
                            source_updated_ticks=excluded.source_updated_ticks,source_order=excluded.source_order,
                            body_complete=excluded.body_complete,final_assistant_answer=excluded.final_assistant_answer,
                            finality_known=excluded.finality_known,unread_candidate=excluded.unread_candidate,
                            body_preview=excluded.body_preview;
                        """;
                    cmd.Parameters.AddWithValue("$complete", item.BodyComplete ? 1 : 0);
                    cmd.Parameters.AddWithValue("$final", item.FinalAssistantAnswer ? 1 : 0);
                    cmd.Parameters.AddWithValue("$known", item.FinalityKnown is bool known ? (known ? 1 : 0) : (object)DBNull.Value);
                    cmd.Parameters.AddWithValue("$candidate", candidate ? 1 : 0);
                    cmd.Parameters.AddWithValue("$preview", CloudDb(item.BodyPreview));
                    cmd.ExecuteNonQuery();
                }
                if (old is null) added++; else updated++;

                // Preserve a known later actual message timestamp during
                // backfill. The provider metadata version remains separate.
                using var activity = connection.CreateCommand();
                activity.Transaction = tx;
                activity.CommandText = """
                    UPDATE cloud_conversations SET latest_message_ticks=$created, latest_excerpt=NULL
                    WHERE thread_id=$thread AND
                       (latest_message_ticks IS NULL OR latest_message_ticks < $created)
                    """;
                activity.Parameters.AddWithValue("$thread", thread.ThreadId);
                activity.Parameters.AddWithValue("$created", item.CreatedAt.UtcTicks);
                activity.ExecuteNonQuery();
            }
            if (latest is bool current)
            {
                SaveCloudRange(thread.ThreadId, entries, current, nextOlderCursor, tx);
                if (retainedOlder is { Count: > 0 })
                    SaveCloudRange(thread.ThreadId, retainedOlder, false, nextOlderCursor, tx);
                if (current && observation is not null)
                    SaveLatestObservation(thread.ThreadId, observation, entries, nextOlderCursor is null, tx);
            }
            if (partialPage) SetCloudHistoryGap(thread.ThreadId, true, tx);
            else if (clearGap) SetCloudHistoryGap(thread.ThreadId, false, tx);
            if (refreshRevision.HasValue) ResolveCloudRefresh(thread.ThreadId, refreshRevision.Value, tx);
            tx.Commit();
            return new(added, updated, unchanged);
        }
    }

    // Exact source IDs from a validated remote page, scoped to its conversation.
    public CloudCachedMessage[] ReadCloudHistoryEntries(CloudConversationIdentity identity, IReadOnlyList<string> sourceIds)
    {
        ValidateCloudIdentity(identity);
        ArgumentNullException.ThrowIfNull(sourceIds);
        if (sourceIds.Count > 100) throw new ValidationException("Cloud history page is too large.");
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var thread = FindCloudThread(identity, tx) ?? throw new KeyNotFoundException();
            var result = new List<CloudCachedMessage>();
            foreach (var sourceId in sourceIds.Distinct(StringComparer.Ordinal))
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT " + CloudMessageColumns +
                    " FROM cloud_history_display WHERE thread_id=$thread AND source_message_id=$source";
                cmd.Parameters.AddWithValue("$thread", thread.ThreadId);
                cmd.Parameters.AddWithValue("$source", RequireCloudKey(sourceId, "Source message ID"));
                using var row = cmd.ExecuteReader();
                if (!row.Read()) throw new KeyNotFoundException();
                result.Add(ReadCloudMessage(row));
            }
            tx.Commit();
            return result.ToArray();
        }
    }

    // Exact cached IDs only. Check both scope and current catalog membership
    // before retrieving any body. These rows never update history cursors,
    // provider state, unread watermarks or cache completeness.
    internal CloudCachedMessage[] ReadCloudBookmarks(string provider, string scope,
        IReadOnlySet<string> observedThreads, IEnumerable<string> requested)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var result = new List<CloudCachedMessage>();
            foreach (var id in requested)
            {
                using var lookup = connection.CreateCommand();
                lookup.Transaction = tx;
                lookup.CommandText = """
                    SELECT h.thread_id FROM cloud_history_display h
                    JOIN cloud_conversations c ON c.thread_id=h.thread_id
                    WHERE h.message_id=$id AND c.provider=$provider AND c.account_scope=$scope
                    AND h.body_complete=1 AND (h.role='user' OR h.final_assistant_answer=1)
                    """;
                lookup.Parameters.AddWithValue("$id", id);
                lookup.Parameters.AddWithValue("$provider", provider);
                lookup.Parameters.AddWithValue("$scope", scope);
                if (lookup.ExecuteScalar() is not string thread || !observedThreads.Contains(thread)) continue;
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT " + CloudMessageColumns +
                    " FROM cloud_history_display WHERE thread_id=$thread AND message_id=$id AND body_complete=1" +
                    " AND (role='user' OR final_assistant_answer=1)";
                cmd.Parameters.AddWithValue("$thread", thread);
                cmd.Parameters.AddWithValue("$id", id);
                using var row = cmd.ExecuteReader();
                if (row.Read()) result.Add(ReadCloudMessage(row));
            }
            tx.Commit();
            return result.ToArray();
        }
    }

    // Use a keyset anchored to a concrete cached ID, not an offset; adding
    // newer or older pages must not shift or duplicate the previously read row.
    public CloudHistoryCachePage ReadCloudHistory(CloudConversationIdentity identity,
        string? beforeMessageId = null, int limit = 50)
    {
        ValidateCloudIdentity(identity);
        ValidateLimit(limit);
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var thread = FindCloudThread(identity, tx) ?? throw new KeyNotFoundException();
            CloudCachedMessage? before = null;
            if (beforeMessageId is not null)
            {
                using var anchor = connection.CreateCommand();
                anchor.Transaction = tx;
                anchor.CommandText = "SELECT " + CloudMessageColumns +
                    " FROM cloud_history_display WHERE thread_id=$thread AND message_id=$id";
                anchor.Parameters.AddWithValue("$thread", thread.ThreadId);
                anchor.Parameters.AddWithValue("$id", beforeMessageId);
                using var row = anchor.ExecuteReader();
                before = row.Read() ? ReadCloudMessage(row) : throw new KeyNotFoundException();
            }
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT " + CloudMessageColumns + " FROM cloud_history_display WHERE thread_id=$thread" +
                (before is null ? "" : """
                     AND (created_ticks,COALESCE(source_order,-1),source_message_id)
                       < ($ticks,$order,$source)
                    """) + " ORDER BY created_ticks DESC,COALESCE(source_order,-1) DESC,source_message_id DESC LIMIT $limit";
            cmd.Parameters.AddWithValue("$thread", thread.ThreadId);
            cmd.Parameters.AddWithValue("$limit", limit + 1);
            if (before is not null)
            {
                cmd.Parameters.AddWithValue("$ticks", before.Entry.CreatedAt.UtcTicks);
                cmd.Parameters.AddWithValue("$order", before.Entry.SourceOrder ?? -1);
                cmd.Parameters.AddWithValue("$source", before.Entry.SourceMessageId);
            }
            var results = new List<CloudCachedMessage>();
            using (var row = cmd.ExecuteReader())
                while (row.Read()) results.Add(ReadCloudMessage(row));
            var more = results.Count > limit;
            if (more) results.RemoveAt(limit);
            results.Reverse();
            tx.Commit();
            return new(results.ToArray(), results.FirstOrDefault()?.MessageId, more);
        }
    }
}
