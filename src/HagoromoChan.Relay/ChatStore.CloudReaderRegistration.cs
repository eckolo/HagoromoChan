namespace HagoromoChan.Relay;

// Separate durable registration, not a provider session or a cache authority.
// The binding is a digest of the local grant, never a provider credential.
public sealed record CloudReaderSavedRegistration(string Binding, bool Shared, Subscription Subscription);
internal sealed record CloudCatalogRegistration(string Binding, bool Shared, string Id);

public sealed partial class ChatStore
{
    private void InitializeCloudReaderRegistration()
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS cloud_reader_registration (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                binding TEXT NOT NULL, shared INTEGER NOT NULL CHECK(shared IN (0,1)),
                id TEXT NOT NULL, callback_url TEXT NOT NULL, secret TEXT NOT NULL,
                refresh_before TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cloud_reader_catalog_membership (
                thread_id TEXT PRIMARY KEY NOT NULL,
                binding TEXT NOT NULL, shared INTEGER NOT NULL, registration_id TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public CloudReaderSavedRegistration? GetCloudReaderRegistration()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            return ReadCloudReaderRegistration();
        }
    }

    private CloudReaderSavedRegistration? ReadCloudReaderRegistration()
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT binding, shared, id, callback_url, secret, refresh_before
            FROM cloud_reader_registration WHERE singleton = 1
            """;
        using var r = cmd.ExecuteReader();
        return r.Read() ? new(r.GetString(0), r.GetInt32(1) == 1,
            new(r.GetString(2), r.GetString(3), r.GetString(4), ParseTimestamp(r.GetString(5)))) : null;
    }

    public void SaveCloudReaderRegistration(CloudReaderSavedRegistration value, DateTimeOffset now, bool preserveCatalog = false)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            var previous = ReadCloudReaderRegistration();
            if (previous is not null && previous.Binding == value.Binding &&
                previous.Subscription.RefreshBefore > now &&
                (previous.Subscription.Id != value.Subscription.Id ||
                 previous.Subscription.CallbackUrl != value.Subscription.CallbackUrl))
                throw new ConflictException("The cloud reader subscription has an active owner.");
            using var tx = connection.BeginTransaction();
            if (!preserveCatalog || previous is null || previous.Binding != value.Binding ||
                previous.Shared != value.Shared || previous.Subscription.Id != value.Subscription.Id ||
                previous.Subscription.CallbackUrl != value.Subscription.CallbackUrl ||
                previous.Subscription.Secret != value.Subscription.Secret || previous.Subscription.RefreshBefore <= now)
            {
                using var clear = connection.CreateCommand();
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM cloud_reader_catalog_membership";
                clear.ExecuteNonQuery();
            }
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO cloud_reader_registration(singleton,binding,shared,id,callback_url,secret,refresh_before)
                VALUES(1,$binding,$shared,$id,$url,$secret,$refresh)
                ON CONFLICT(singleton) DO UPDATE SET binding=excluded.binding,shared=excluded.shared,
                    id=excluded.id,callback_url=excluded.callback_url,secret=excluded.secret,refresh_before=excluded.refresh_before
                """;
            cmd.Parameters.AddWithValue("$binding", value.Binding);
            cmd.Parameters.AddWithValue("$shared", value.Shared ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", value.Subscription.Id);
            cmd.Parameters.AddWithValue("$url", value.Subscription.CallbackUrl);
            cmd.Parameters.AddWithValue("$secret", value.Subscription.Secret);
            cmd.Parameters.AddWithValue("$refresh", Timestamp(value.Subscription.RefreshBefore));
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public void RemoveCloudReaderRegistration(string id, bool shared, string? binding = null)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            using var tx = connection.BeginTransaction();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM cloud_reader_registration
                WHERE id=$id AND shared=$shared AND ($binding IS NULL OR binding=$binding)
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$shared", shared ? 1 : 0);
            cmd.Parameters.AddWithValue("$binding", (object?)binding ?? DBNull.Value);
            if (cmd.ExecuteNonQuery() > 0)
            {
                using var clear = connection.CreateCommand();
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM cloud_reader_catalog_membership";
                clear.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    private bool MatchesCatalogRegistration(CloudCatalogRegistration key) =>
        ReadCloudReaderRegistration() is { } saved && saved.Binding == key.Binding &&
        saved.Shared == key.Shared && saved.Subscription.Id == key.Id;

    // Return only membership from a previously exhausted authenticated catalog.
    // No old or never-observed cached row is implicitly part of that membership.
    internal HashSet<string> ReadCloudCatalogMembership(CloudCatalogRegistration key)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (!MatchesCatalogRegistration(key)) return [];
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT thread_id FROM cloud_reader_catalog_membership
                WHERE binding=$binding AND shared=$shared AND registration_id=$id
                """;
            cmd.Parameters.AddWithValue("$binding", key.Binding);
            cmd.Parameters.AddWithValue("$shared", key.Shared ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", key.Id);
            using var row = cmd.ExecuteReader();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            while (row.Read()) ids.Add(row.GetString(0));
            return ids;
        }
    }

    internal void SaveCloudCatalogMembership(CloudCatalogRegistration key, IEnumerable<string> threadIds)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (!MatchesCatalogRegistration(key)) return;
            using var tx = connection.BeginTransaction();
            using (var clear = connection.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM cloud_reader_catalog_membership";
                clear.ExecuteNonQuery();
            }
            using var insert = connection.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO cloud_reader_catalog_membership(thread_id,binding,shared,registration_id)
                VALUES($thread,$binding,$shared,$id)
                """;
            var thread = insert.Parameters.AddWithValue("$thread", "");
            insert.Parameters.AddWithValue("$binding", key.Binding);
            insert.Parameters.AddWithValue("$shared", key.Shared ? 1 : 0);
            insert.Parameters.AddWithValue("$id", key.Id);
            foreach (var id in threadIds.Distinct(StringComparer.Ordinal))
            {
                thread.Value = id;
                insert.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }
}
