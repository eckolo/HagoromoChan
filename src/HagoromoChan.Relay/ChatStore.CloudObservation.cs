using HagoromoChan.Contracts;
using Microsoft.Data.Sqlite;

namespace HagoromoChan.Relay;

public sealed partial class ChatStore
{
    private void InitializeCloudObservationTables()
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS cloud_observation (
                thread_id TEXT PRIMARY KEY NOT NULL REFERENCES cloud_conversations(thread_id),
                established INTEGER NOT NULL CHECK(established IN (0,1)),
                latest_ticks INTEGER,
                latest_order INTEGER
            );
            CREATE TABLE IF NOT EXISTS cloud_verified_range (
                thread_id TEXT PRIMARY KEY NOT NULL REFERENCES cloud_conversations(thread_id),
                next_older_cursor TEXT,
                exhausted INTEGER NOT NULL CHECK(exhausted IN (0,1))
            );
            CREATE TABLE IF NOT EXISTS cloud_verified_range_items (
                thread_id TEXT NOT NULL REFERENCES cloud_conversations(thread_id),
                message_id TEXT NOT NULL REFERENCES cloud_history(message_id),
                PRIMARY KEY(thread_id,message_id)
            );
            CREATE TABLE IF NOT EXISTS cloud_history_refresh_queue (
                thread_id TEXT PRIMARY KEY NOT NULL REFERENCES cloud_conversations(thread_id),
                source_updated_ticks INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cloud_unread (
                thread_id TEXT NOT NULL REFERENCES cloud_conversations(thread_id),
                message_id TEXT NOT NULL REFERENCES cloud_history(message_id),
                PRIMARY KEY(thread_id,message_id)
            );
            """;
        command.ExecuteNonQuery();
    }

    internal sealed record Observation(bool Established, long? LatestTicks, long? LatestOrder)
    {
        public bool IsNewer(CloudHistoryEntry e) => Established &&
            (!LatestTicks.HasValue || e.CreatedAt.UtcTicks > LatestTicks ||
             e.CreatedAt.UtcTicks == LatestTicks && LatestOrder.HasValue &&
             e.SourceOrder.HasValue && e.SourceOrder > LatestOrder);
    }

    internal Observation ReadCloudObservation(CloudConversationIdentity identity)
    {
        ValidateCloudIdentity(identity);
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var thread = FindCloudThread(identity, tx) ?? throw new KeyNotFoundException();
            var observation = ReadOrCreateObservation(thread, tx);
            tx.Commit();
            return observation;
        }
    }

    private void ResolveCloudRefresh(string thread, DateTimeOffset revision, SqliteTransaction tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM cloud_history_refresh_queue WHERE thread_id=$thread AND source_updated_ticks=$revision";
        cmd.Parameters.AddWithValue("$thread", thread);
        cmd.Parameters.AddWithValue("$revision", revision.UtcTicks);
        cmd.ExecuteNonQuery();
    }

    // Initial catalog metadata may establish a baseline only once. Unknown
    // actual latest-message time remains unknown, not the provider's update time.
    public void EnsureCloudObservation(CloudConversationIdentity identity)
    {
        ValidateCloudIdentity(identity);
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var thread = FindCloudThread(identity, tx) ?? throw new KeyNotFoundException();
            _ = ReadOrCreateObservation(thread, tx);
            tx.Commit();
        }
    }

    private Observation ReadOrCreateObservation(CloudConversationThread thread, SqliteTransaction tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO cloud_observation(thread_id,established,latest_ticks,latest_order)
            VALUES($thread,$established,$latest,NULL)
            """;
        cmd.Parameters.AddWithValue("$thread", thread.ThreadId);
        cmd.Parameters.AddWithValue("$established", thread.Metadata.LatestMessageAt.HasValue ? 1 : 0);
        cmd.Parameters.AddWithValue("$latest", CloudDb(thread.Metadata.LatestMessageAt));
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT established,latest_ticks,latest_order FROM cloud_observation WHERE thread_id=$thread";
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw new InvalidOperationException("Cloud observation missing.");
        return new(row.GetInt64(0) != 0, row.IsDBNull(1) ? null : row.GetInt64(1),
            row.IsDBNull(2) ? null : row.GetInt64(2));
    }

    private void AddCloudUnread(string thread, string message, SqliteTransaction tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO cloud_unread(thread_id,message_id) VALUES($thread,$message)";
        cmd.Parameters.AddWithValue("$thread", thread);
        cmd.Parameters.AddWithValue("$message", message);
        cmd.ExecuteNonQuery();
    }

    private void SaveLatestObservation(string thread, Observation previous,
        IReadOnlyList<CloudHistoryEntry> entries, bool terminal, SqliteTransaction tx)
    {
        var next = previous;
        var newest = entries.OrderBy(e => e.CreatedAt).ThenBy(e => e.SourceOrder ?? -1).LastOrDefault();
        if (newest is not null &&
            (!previous.LatestTicks.HasValue || newest.CreatedAt.UtcTicks > previous.LatestTicks ||
             newest.CreatedAt.UtcTicks == previous.LatestTicks && newest.SourceOrder.HasValue &&
             (!previous.LatestOrder.HasValue || newest.SourceOrder > previous.LatestOrder)))
            next = new(true, newest.CreatedAt.UtcTicks, newest.SourceOrder);
        else if (!previous.Established && terminal && entries.Count == 0)
            next = new(true, null, null); // positively observed empty current history
        else if (!previous.Established && newest is not null)
            next = new(true, newest.CreatedAt.UtcTicks, newest.SourceOrder);
        if (next == previous) return;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE cloud_observation SET established=$established,latest_ticks=$latest,latest_order=$order
            WHERE thread_id=$thread
            """;
        cmd.Parameters.AddWithValue("$thread", thread);
        cmd.Parameters.AddWithValue("$established", next.Established ? 1 : 0);
        cmd.Parameters.AddWithValue("$latest", (object?)next.LatestTicks ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$order", (object?)next.LatestOrder ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    // The saved range is purely evidence of earlier complete page receipts.
    // A new authorization session must re-establish the remote boundary.
    private void SaveCloudRange(string thread, IReadOnlyList<CloudHistoryEntry> entries,
        bool latest, string? cursor, SqliteTransaction tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$thread", thread);
        if (!latest)
        {
            cmd.CommandText = "SELECT 1 FROM cloud_verified_range WHERE thread_id=$thread";
            if (cmd.ExecuteScalar() is null) throw new ValidationException("Older page has no verified range.");
        }
        else
        {
            cmd.CommandText = "DELETE FROM cloud_verified_range_items WHERE thread_id=$thread";
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = """
            INSERT INTO cloud_verified_range(thread_id,next_older_cursor,exhausted) VALUES($thread,$cursor,$end)
            ON CONFLICT(thread_id) DO UPDATE SET next_older_cursor=excluded.next_older_cursor,exhausted=excluded.exhausted
            """;
        cmd.Parameters.AddWithValue("$cursor", CloudDb(cursor));
        cmd.Parameters.AddWithValue("$end", cursor is null ? 1 : 0);
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            INSERT OR IGNORE INTO cloud_verified_range_items(thread_id,message_id)
            SELECT thread_id,message_id FROM cloud_history WHERE thread_id=$thread AND source_message_id=$source
            """;
        var source = cmd.Parameters.Add("$source", SqliteType.Text);
        foreach (var entry in entries)
        {
            source.Value = entry.SourceMessageId;
            cmd.ExecuteNonQuery();
        }
    }

    public CloudSavedHistoryRange? ReadCloudSavedRange(CloudConversationIdentity identity, int limit = 100)
    {
        ValidateCloudIdentity(identity);
        ValidateLimit(limit);
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var thread = FindCloudThread(identity, tx) ?? throw new KeyNotFoundException();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$thread", thread.ThreadId);
            cmd.CommandText = "SELECT next_older_cursor,exhausted FROM cloud_verified_range WHERE thread_id=$thread";
            string? cursor;
            bool end;
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read()) return null;
                cursor = CloudString(row, 0);
                end = row.GetInt64(1) != 0;
            }
            cmd.CommandText = "SELECT " + CloudMessageColumns +
                " FROM cloud_history WHERE thread_id=$thread AND message_id IN " +
                "(SELECT message_id FROM cloud_verified_range_items WHERE thread_id=$thread) " +
                "ORDER BY created_ticks DESC,COALESCE(source_order,-1) DESC,source_message_id DESC LIMIT $limit";
            cmd.Parameters.AddWithValue("$limit", limit + 1);
            var messages = new List<CloudCachedMessage>();
            using (var row = cmd.ExecuteReader())
                while (row.Read()) messages.Add(ReadCloudMessage(row));
            bool more = messages.Count > limit;
            if (more) messages.RemoveAt(limit);
            messages.Reverse();
            tx.Commit();
            return new(messages.ToArray(), cursor, end, more);
        }
    }

    // Record a candidate in the same transaction as the metadata revision,
    // not after the update. A crash cannot consume an unexamined provider
    // revision. A candidate is not evidence of new user-visible messages.
    private void QueueCloudHistoryRefresh(string thread, DateTimeOffset revision, SqliteTransaction tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO cloud_history_refresh_queue(thread_id,source_updated_ticks) VALUES($thread,$revision)
            ON CONFLICT(thread_id) DO UPDATE SET source_updated_ticks=
                MAX(source_updated_ticks,excluded.source_updated_ticks)
            """;
        cmd.Parameters.AddWithValue("$thread", thread);
        cmd.Parameters.AddWithValue("$revision", revision.UtcTicks);
        cmd.ExecuteNonQuery();
    }

    // A user's explicit latest read also requires a durable observation
    // boundary. A catalog refresh might not have noticed a change yet.
    internal DateTimeOffset EnsureCloudRefreshCandidate(CloudConversationIdentity identity)
    {
        ValidateCloudIdentity(identity);
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var thread = FindCloudThread(identity, tx) ?? throw new KeyNotFoundException();
            QueueCloudHistoryRefresh(thread.ThreadId, thread.Metadata.SourceUpdatedAt, tx);
            tx.Commit();
            return thread.Metadata.SourceUpdatedAt;
        }
    }

    public DateTimeOffset? ReadCloudRefreshCandidate(CloudConversationIdentity identity)
    {
        ValidateCloudIdentity(identity);
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var thread = FindCloudThread(identity, tx) ?? throw new KeyNotFoundException();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT source_updated_ticks FROM cloud_history_refresh_queue WHERE thread_id=$thread";
            cmd.Parameters.AddWithValue("$thread", thread.ThreadId);
            var result = cmd.ExecuteScalar();
            tx.Commit();
            return result is long ticks ? CloudTime(ticks) : null;
        }
    }

    public string[] ReadCloudUnread(CloudConversationIdentity identity)
    {
        ValidateCloudIdentity(identity);
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var thread = FindCloudThread(identity, tx) ?? throw new KeyNotFoundException();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$thread", thread.ThreadId);
            cmd.CommandText = "SELECT message_id FROM cloud_unread WHERE thread_id=$thread ORDER BY message_id";
            var ids = new List<string>();
            using (var row = cmd.ExecuteReader()) while (row.Read()) ids.Add(row.GetString(0));
            tx.Commit();
            return ids.ToArray();
        }
    }

    public void MarkCloudRead(CloudConversationIdentity identity, IReadOnlyList<string> messages)
    {
        ValidateCloudIdentity(identity);
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count > 1000) throw new ValidationException("Too many unread IDs.");
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            var thread = FindCloudThread(identity, tx) ?? throw new KeyNotFoundException();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM cloud_unread WHERE thread_id=$thread AND message_id=$message";
            cmd.Parameters.AddWithValue("$thread", thread.ThreadId);
            var id = cmd.Parameters.Add("$message", SqliteType.Text);
            foreach (var value in messages)
            {
                id.Value = RequireCloudKey(value, "Message ID");
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }
}
