using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// Candidate scheduling boundary only. No transport, timer, Desktop binding,
// configuration activation or automatic POST in this unit.
// A caller may reserve once on a coarse presentation observation, then reports
// the verified outcome of the *same* reservation. All actual requests still
// must pass the existing locally authenticated, serialized Exchange gate.
internal enum AssistantRefreshOutcome
{
    VerifiedSnapshot,    // matching completed, valid lease; not HTTP 202 alone
    NotDispatched,       // positively established before any wake
    Unavailable,         // no valid snapshot or uncertain dispatch / timeout
    AuthorizationLost
}

internal readonly record struct AssistantRefreshObservation(
    bool ContextEnabled, bool AutomaticEnabled, bool PresentationActive,
    Guid? VerifiedSession, bool PendingOperation, long? LeaseExpiresAtMs);

internal readonly record struct AssistantRefreshReservation(
    long Number, Guid Session, long RequestedAtMs, long DeadlineMs);

internal sealed class AssistantContextRefreshPolicy
{
    // A small margin above the current five-minute relay floor; observed
    // dedicated task limit 12/h. Neither is an entitlement to model capacity.
    internal const long MinimumIntervalMs=310000;
    internal const long StartupQuietMs=MinimumIntervalMs;
    internal const long FailureBackoffMs=620000;
    internal const long ReplyWindowMs=AssistantContextCache.ReplyWindowMs;
    internal const long RefreshLeadMs=30000;

    private readonly object gate = new();
    private long lastObservation, notBefore, sequence;
    private bool stopped;
    private readonly HashSet<Guid> deniedSessions = new();
    private AssistantRefreshReservation? active;

    public AssistantContextRefreshPolicy(long startedAtMs)
    {
        stopped = startedAtMs < 0 || startedAtMs > long.MaxValue - FailureBackoffMs;
        lastObservation = startedAtMs;
        notBefore = stopped ? long.MaxValue : startedAtMs + StartupQuietMs;
    }

    private bool Sample(long now)
    {
        // Monotonic rollback or overflowing arithmetic is not a reason to
        // open a fresh request window.
        if (stopped || now < lastObservation || now < 0 || now > long.MaxValue - FailureBackoffMs)
        { stopped = true; active = null; return false; }
        lastObservation = now;
        if (active is { } expired && now >= expired.DeadlineMs)
        {
            active = null;
            notBefore = Math.Max(notBefore, expired.RequestedAtMs + FailureBackoffMs);
        }
        return true;
    }

    // Optional surface state is supplied independently of each motion choice.
    // A missing/unknown session or demand is false; there is no synthetic
    // fallback authorization. An expiring lease never extends itself.
    internal AssistantRefreshReservation? TryReserve(AssistantRefreshObservation view, long nowMs)
    {
        lock (gate)
        {
            if (!Sample(nowMs) || !view.ContextEnabled || !view.AutomaticEnabled ||
                !view.PresentationActive || view.VerifiedSession is not Guid session ||
                session == Guid.Empty || deniedSessions.Contains(session) || view.PendingOperation ||
                nowMs < notBefore || active is not null ||
                view.LeaseExpiresAtMs is long expiry && (expiry < 0 || expiry > nowMs+RefreshLeadMs))
                return null;
            if (sequence == long.MaxValue) { stopped=true; return null; }
            var reservation = new AssistantRefreshReservation(++sequence,session,nowMs,nowMs+ReplyWindowMs);
            // The slot is consumed before caller can dispatch; neither a
            // failed send nor toggling a setting reopens the same window.
            notBefore = nowMs + MinimumIntervalMs;
            active = reservation;
            return reservation;
        }
    }

    internal bool Complete(AssistantRefreshReservation reservation, AssistantRefreshOutcome outcome, long nowMs)
    {
        lock (gate)
        {
            if (!Sample(nowMs) || active != reservation || !Enum.IsDefined(outcome)) return false;
            active = null;
            if (outcome is AssistantRefreshOutcome.Unavailable or AssistantRefreshOutcome.NotDispatched)
                notBefore = Math.Max(notBefore, reservation.RequestedAtMs + FailureBackoffMs);
            else if (outcome == AssistantRefreshOutcome.AuthorizationLost)
            {
                deniedSessions.Add(reservation.Session);
                // Bound the tiny in-memory denial history. Unusual repeated
                // authorization loss cannot turn into an unbounded allocation.
                if (deniedSessions.Count >= 32) stopped = true;
            }
            return true;
        }
    }

    // Closing is terminal for this controller. A new process starts with
    // StartupQuietMs, so a restart cannot initiate an immediate burst.
    internal void Stop()
    {
        lock (gate) { stopped=true; active=null; }
    }
}
