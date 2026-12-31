using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// Deliberately independent of the coordinator, mailbox and store locks.
// Only the verified coordinator's actual synchronous execution scope can
// publish entries. HTTP reads cannot start work or renew its authority.
internal sealed class CloudReaderActivityTracker(TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly object gate = new();
    private sealed record Authority(Guid Session, string Scope, DateTimeOffset ExpiresAt, Func<bool>? StillCurrent);
    private sealed record Running(CloudReaderActivityEntry Entry, long StartedTick);
    private Authority? authority;
    private readonly Dictionary<Guid, Running> running = [];
    private readonly Dictionary<Guid, DateTimeOffset> seen = [];
    private long sequence;
    private long beginCount;
    // Diagnostic/test count only; does not keep a completed job alive.
    internal long BeginCount { get { lock (gate) return beginCount; } }

    internal void Authorize(Guid session, string scope, DateTimeOffset expires, Func<bool>? stillCurrent)
    {
        lock (gate)
        {
            if (authority is not { } prior || prior.Session != session || prior.Scope != scope)
            {
                running.Clear();
                seen.Clear();
            }
            authority = new(session, scope, expires, stillCurrent);
        }
    }

    internal void Revoke(Guid session)
    {
        lock (gate)
        {
            if (authority?.Session != session) return;
            authority = null;
            running.Clear();
            seen.Clear();
        }
    }

    internal IDisposable? Begin(Guid session, CloudReaderOperation? operation, string? threadId,
        CloudConversationIdentity? expectedIdentity = null)
    {
        if (operation is null || operation.RequestId == Guid.Empty ||
            operation.Provider != "chatgpt" ||
            !(operation.Kind == "catalog" && operation.Identity is null && expectedIdentity is null && threadId is null ||
              operation.Kind == "history" && operation.Identity is not null && expectedIdentity is not null &&
              operation.Identity == expectedIdentity && expectedIdentity.Provider == operation.Provider &&
              expectedIdentity.AccountScope == operation.AccountScope && ValidThread(threadId)))
            return null;
        lock (gate)
        {
            var now = time.GetUtcNow();
            if (authority is not { } current || current.Session != session || current.Scope != operation.AccountScope ||
                current.ExpiresAt <= now || operation.ExpiresAt <= now) return null;
            foreach (var id in seen.Where(item => item.Value <= now).Select(item => item.Key).ToArray())
                seen.Remove(id);
            if (!seen.TryAdd(operation.RequestId, operation.ExpiresAt)) return null;
            var expires = operation.ExpiresAt < current.ExpiresAt ? operation.ExpiresAt : current.ExpiresAt;
            running.Add(operation.RequestId, new(new(operation.RequestId, threadId, now, expires), time.GetTimestamp()));
            beginCount++;
            return new Scope(this, session, operation.RequestId);
        }
    }

    // Catalog thread IDs are canonical D-format UUIDs; cloud_... denotes
    // message IDs and must not pass the thread authority check.
    private static bool ValidThread(string? id) => Guid.TryParseExact(id, "D", out var guid) &&
        guid != Guid.Empty && string.Equals(id, guid.ToString("D"), StringComparison.Ordinal);

    internal CloudReaderActivitySnapshot Snapshot()
    {
        Authority? current;
        lock (gate) current = authority;
        // Grant revalidation is outside the tiny snapshot lock. A concurrent
        // replacement/revocation or expiry cannot publish the old generation.
        var verified = current is not null && current.StillCurrent?.Invoke() != false;
        lock (gate)
        {
            var now = time.GetUtcNow();
            var live = verified && ReferenceEquals(authority, current) && current!.ExpiresAt > now;
            var entries = live ? running.Values.Where(item =>
                item.Entry.StartedAt <= now && item.Entry.OperationExpiresAt > now &&
                now - item.Entry.StartedAt <= TimeSpan.FromSeconds(15) &&
                time.GetElapsedTime(item.StartedTick) <= TimeSpan.FromSeconds(15))
                .Select(item => item.Entry with { ElapsedMs = (long)time.GetElapsedTime(item.StartedTick).TotalMilliseconds }).ToArray() : Array.Empty<CloudReaderActivityEntry>();
            return new(CloudReaderActivitySnapshot.LocalActor, CloudReaderActivitySnapshot.ProtocolVersion,
                live ? current!.Session : null, ++sequence, now, live ? current!.ExpiresAt : null, entries);
        }
    }

    private sealed class Scope(CloudReaderActivityTracker owner, Guid session, Guid operation) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (owner.gate)
                if (owner.authority?.Session == session) owner.running.Remove(operation);
        }
    }
}
