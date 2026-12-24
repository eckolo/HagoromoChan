namespace HagoromoChan.Relay;

// Separate durable registration, not a provider session or a cache authority.
// The binding is a digest of the local grant, never a provider credential.
public sealed record CloudReaderSavedRegistration(string Binding, bool Shared, Subscription Subscription);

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

    public void SaveCloudReaderRegistration(CloudReaderSavedRegistration value, DateTimeOffset now)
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
            using var cmd = connection.CreateCommand();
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
        }
    }

    public void RemoveCloudReaderRegistration(string id, bool shared, string? binding = null)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                DELETE FROM cloud_reader_registration
                WHERE id=$id AND shared=$shared AND ($binding IS NULL OR binding=$binding)
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$shared", shared ? 1 : 0);
            cmd.Parameters.AddWithValue("$binding", (object?)binding ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }
}
