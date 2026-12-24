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
        InitializeCloudObservationTables();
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
        if (metadata.ProjectId is not null) RequireCloudKey(metadata.ProjectId, "Project ID");
        ValidateCloudLabel(metadata.ProjectName, "Project name");
        if ((!metadata.ProjectKnown && (metadata.ProjectId is not null || metadata.ProjectName is not null)) ||
            (metadata.ProjectId is null && metadata.ProjectName is not null))
            throw new ValidationException("Project metadata is inconsistent.");
        ValidateCloudLabel(metadata.LatestExcerpt, "Conversation excerpt");
        if (metadata.LatestMessageAt is null && metadata.LatestExcerpt is not null)
            throw new ValidationException("Excerpt does not identify a verified latest message.");
    }

    private static DateTimeOffset CloudTime(long ticks) => new(ticks, TimeSpan.Zero);
    private static object CloudDb(string? value) => (object?)value ?? DBNull.Value;
    private static object CloudDb(DateTimeOffset? value) => (object?)value?.UtcTicks ?? DBNull.Value;
    private static string? CloudString(SqliteDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.GetString(ordinal);

    private const string CloudThreadColumns = """
        thread_id, provider, account_scope, conversation_id, kind, title, project_known,
        project_id, project_name, source_updated_ticks, latest_message_ticks, latest_excerpt
        """;

    private static CloudConversationThread ReadCloudThread(SqliteDataReader row) => new(
        row.GetString(0), new(new(row.GetString(1), row.GetString(2), row.GetString(3)),
            row.GetString(4), CloudString(row, 5), row.GetInt64(6) != 0,
            CloudString(row, 7), CloudString(row, 8), CloudTime(row.GetInt64(9)),
            row.IsDBNull(10) ? null : CloudTime(row.GetInt64(10)), CloudString(row, 11)));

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
            if (old is not null &&
                metadata.SourceUpdatedAt < old.Metadata.SourceUpdatedAt)
            {
                tx.Commit();
                return old;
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
                    ProjectKnown = next.ProjectKnown || before.ProjectKnown,
                    ProjectId = next.ProjectKnown ? next.ProjectId : before.ProjectId,
                    ProjectName = !next.ProjectKnown ? before.ProjectName :
                        next.ProjectId is not null && next.ProjectId == before.ProjectId
                            ? next.ProjectName ?? before.ProjectName : next.ProjectName
                };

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
                    if (before.Title is not null && metadata.Title is not null && metadata.Title != before.Title)
                        throw new ConflictException("Conflicting cloud title at the same source revision.");
                    if (before.ProjectKnown && metadata.ProjectKnown && before.ProjectId != metadata.ProjectId)
                        throw new ConflictException("Conflicting cloud project at the same source revision.");
                    if (before.Kind != metadata.Kind)
                        throw new ConflictException("Conflicting cloud conversation kind at the same source revision.");
                    if (before.ProjectName is not null && metadata.ProjectName is not null &&
                        before.ProjectId == metadata.ProjectId && before.ProjectName != metadata.ProjectName)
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
            if (queueRefreshOnChange && old is not null && next.SourceUpdatedAt > old.Metadata.SourceUpdatedAt)
                QueueCloudHistoryRefresh(id, next.SourceUpdatedAt, tx);
            tx.Commit();
            return new CloudConversationThread(id, next);
        }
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
            !entry.BodyComplete || (entry.Role == "assistant") != entry.FinalAssistantAnswer ||
            entry.Text is null || entry.Text.Length > ConversationTextLimits.ExtendedHttpRequestBytes ||
            entry.SourceUpdatedAt < entry.CreatedAt || entry.SourceOrder is < 0)
            throw new ValidationException("Cloud history item is incomplete or invalid.");
    }

    private const string CloudMessageColumns = """
        message_id,thread_id,source_message_id,role,body,created_ticks,source_updated_ticks,source_order
        """;
    private static CloudCachedMessage ReadCloudMessage(SqliteDataReader row) => new(
        row.GetString(0), row.GetString(1), new(row.GetString(2), row.GetString(3),
            row.GetString(4), CloudTime(row.GetInt64(5)), CloudTime(row.GetInt64(6)),
            row.IsDBNull(7) ? null : row.GetInt64(7), true, row.GetString(3) == "assistant"));

    // Atomically apply an authorized, complete visible page. Incomplete
    // items are rejected without advancing a checkpoint or showing fiction.
    // The reader controls remote cursors; this is the persisted local cache.
    public CloudHistoryCacheReceipt ApplyCloudHistory(
        CloudConversationIdentity identity, IReadOnlyList<CloudHistoryEntry> entries) =>
        ApplyCloudHistoryCore(identity, entries, null, null);

    public CloudHistoryCacheReceipt ApplyObservedCloudHistory(CloudConversationIdentity identity,
        IReadOnlyList<CloudHistoryEntry> entries, bool latest, string? nextOlderCursor) =>
        ApplyCloudHistoryCore(identity, entries, latest, nextOlderCursor);

    internal const int MaxCatchupEntries = 10_000;
    internal const long MaxCatchupChars = 16 * 1024 * 1024;

    // The coordinator must have verified a complete chain down to the fixed
    // observation boundary (or provider terminal), not just the newest page.
    internal CloudHistoryCacheReceipt ApplyCloudCatchup(CloudConversationIdentity identity,
        IReadOnlyList<CloudHistoryEntry> entries, string? cursor, Observation baseline,
        DateTimeOffset revision, IReadOnlyList<CloudHistoryEntry>? retainedOlder = null) =>
        ApplyCloudHistoryCore(identity, entries, true, cursor, baseline, revision, retainedOlder);

    private CloudHistoryCacheReceipt ApplyCloudHistoryCore(CloudConversationIdentity identity,
        IReadOnlyList<CloudHistoryEntry> entries, bool? latest, string? nextOlderCursor,
        Observation? expected = null, DateTimeOffset? refreshRevision = null,
        IReadOnlyList<CloudHistoryEntry>? retainedOlder = null)
    {
        ValidateCloudIdentity(identity);
        if (nextOlderCursor is { Length: < 1 or > 8192 }) throw new ValidationException("Invalid saved cursor.");
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count > (expected is null ? 100 : MaxCatchupEntries) ||
            expected is not null && entries.Sum(e => (long)(e?.Text?.Length ?? 0)) > MaxCatchupChars)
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
            foreach (var item in entries)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT " + CloudMessageColumns +
                    " FROM cloud_history WHERE thread_id=$thread AND source_message_id=$remote";
                cmd.Parameters.AddWithValue("$thread", thread.ThreadId);
                cmd.Parameters.AddWithValue("$remote", item.SourceMessageId);
                CloudCachedMessage? old;
                using (var row = cmd.ExecuteReader()) old = row.Read() ? ReadCloudMessage(row) : null;
                if (old is not null)
                {
                    if (old.Entry == item) { unchanged++; continue; }
                    if (item.SourceUpdatedAt < old.Entry.SourceUpdatedAt) { unchanged++; continue; }
                    if (old.Entry.Role != item.Role || old.Entry.CreatedAt != item.CreatedAt ||
                        item.SourceUpdatedAt == old.Entry.SourceUpdatedAt)
                        throw new ConflictException("Cloud message identity or revision conflicts.");
                }

                var id = old?.MessageId ?? "cloud_" + Guid.NewGuid().ToString("N");
                cmd.CommandText = """
                    INSERT INTO cloud_history(message_id,thread_id,source_message_id,role,body,
                        created_ticks,source_updated_ticks,source_order)
                    VALUES($id,$thread,$remote,$role,$body,$created,$updated,$order)
                    ON CONFLICT(thread_id,source_message_id) DO UPDATE SET
                        body=excluded.body,source_updated_ticks=excluded.source_updated_ticks,source_order=excluded.source_order
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$role", item.Role);
                cmd.Parameters.AddWithValue("$body", item.Text);
                cmd.Parameters.AddWithValue("$created", item.CreatedAt.UtcTicks);
                cmd.Parameters.AddWithValue("$updated", item.SourceUpdatedAt.UtcTicks);
                cmd.Parameters.AddWithValue("$order", (object?)item.SourceOrder ?? DBNull.Value);
                cmd.ExecuteNonQuery();
                if (old is null)
                {
                    added++;
                    if (item.FinalAssistantAnswer && observation?.IsNewer(item) == true)
                        AddCloudUnread(thread.ThreadId, id, tx);
                }
                else updated++;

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
                    " FROM cloud_history WHERE thread_id=$thread AND source_message_id=$source";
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
                    " FROM cloud_history WHERE thread_id=$thread AND message_id=$id";
                anchor.Parameters.AddWithValue("$thread", thread.ThreadId);
                anchor.Parameters.AddWithValue("$id", beforeMessageId);
                using var row = anchor.ExecuteReader();
                before = row.Read() ? ReadCloudMessage(row) : throw new KeyNotFoundException();
            }
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT " + CloudMessageColumns + " FROM cloud_history WHERE thread_id=$thread" +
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
