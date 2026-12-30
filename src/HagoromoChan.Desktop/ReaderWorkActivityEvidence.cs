using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

internal sealed record ReaderWorkActivityEvidence(string OperationId, Guid SessionId, string? ThreadId,
    long ExpiresAt);

// Validates the dedicated local observation, then converts only the remaining
// absolute lease into desktop monotonic time. Neither reception nor a repeated
// version may extend an old observation. Unknown/unsupported states fail closed.
internal sealed class ReaderWorkActivityObservation
{
    private Guid? epoch;
    private long sequence;
    private ReaderWorkActivityEvidence[] running = [];
    private const int MaxSampleMs = 1000;
    private const int MinimumRunningMs = 750;

    internal void Clear(Guid? session)
    {
        if (epoch != session)
        {
            epoch = session;
            sequence = 0;
        }
        running = [];
    }

    internal void Observe(CloudReaderActivitySnapshot? sample, Guid? session, DateTimeOffset requestedUtc,
        DateTimeOffset receivedUtc, long requestedAt, long receivedAt)
    {
        if (epoch != session) Clear(session);
        if (sample is null || session is null || session == Guid.Empty || sample.SessionId != session ||
            sample.Actor != CloudReaderActivitySnapshot.LocalActor ||
            sample.Version != CloudReaderActivitySnapshot.ProtocolVersion)
        {
            Clear(session);
            return;
        }
        // A delayed snapshot must not replace a newer end or running state.
        if (sample.Sequence <= sequence) return;
        sequence = sample.Sequence;
        running = [];
        var elapsed = receivedAt - requestedAt;
        if (elapsed < 0 || elapsed > MaxSampleMs ||
            receivedUtc < requestedUtc ||
            Math.Abs((receivedUtc - requestedUtc).TotalMilliseconds - elapsed) > 250 ||
            sample.ObservedAt < requestedUtc.AddMilliseconds(-250) || sample.ObservedAt > receivedUtc.AddMilliseconds(250) ||
            sample.AuthorityExpiresAt is not { } authority || authority <= receivedUtc ||
            sample.Running is null || sample.Running.Length > 64 ||
            sample.Running.Any(e => e is null) ||
            sample.Running.Select(e => e.OperationId).Distinct().Count() != sample.Running.Length)
            return;

        var list = new List<ReaderWorkActivityEvidence>();
        foreach (var entry in sample.Running)
        {
            if (entry.OperationId == Guid.Empty || !ValidThread(entry.ThreadId) ||
                entry.StartedAt > sample.ObservedAt ||
                sample.ObservedAt - entry.StartedAt > TimeSpan.FromSeconds(15) ||
                entry.OperationExpiresAt <= receivedUtc)
                continue;
            var wallElapsed = (sample.ObservedAt - entry.StartedAt).TotalMilliseconds;
            if (wallElapsed < MinimumRunningMs || entry.ElapsedMs < MinimumRunningMs || entry.ElapsedMs > 15000 ||
                Math.Abs(wallElapsed - entry.ElapsedMs) > 250) continue;
            var expiry = new[] { entry.OperationExpiresAt, authority, entry.StartedAt.AddSeconds(15),
                sample.ObservedAt.AddMilliseconds(MaxSampleMs) }.Min();
            var remaining = Math.Min(MaxSampleMs, (long)Math.Floor((expiry - receivedUtc).TotalMilliseconds));
            if (remaining <= 0) continue;
            list.Add(new(entry.OperationId.ToString("D"), session.Value, entry.ThreadId, receivedAt + remaining));
        }
        running = list.ToArray();
    }

    internal ReaderWorkActivityEvidence? Current(Guid? session, string? visibleThread, long now)
    {
        if (session is null || epoch != session) return null;
        // The currently viewed related conversation has priority; initial
        // catalog is account-wide and supplies no invented conversation ID.
        return running.Where(e => e.ExpiresAt > now &&
                (e.ThreadId is null || StringComparer.Ordinal.Equals(e.ThreadId, visibleThread)))
            .OrderBy(e => e.ThreadId is null).ThenBy(e => e.OperationId, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static bool ValidThread(string? id) => id is null ||
        Guid.TryParseExact(id, "D", out var guid) && guid != Guid.Empty &&
        string.Equals(id, guid.ToString("D"), StringComparison.Ordinal);
}
