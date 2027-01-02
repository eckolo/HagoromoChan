namespace HagoromoChan.Contracts;

// Same-machine view; authoritative monotonic values use host TickCount64 (not
// a remote producer's clock). Exact V1 bytes, not a re-serialized object.
public sealed record AssistantContextLocalLease(Guid OperationId, long ExpiresAtMs, byte[] SnapshotJson);
public sealed record AssistantContextLocalView(bool Enabled, Guid? SessionId, Guid? PendingOperationId,
    long ObservedAtMs, DateTimeOffset ObservedAtUtc, AssistantContextLocalLease? Lease);
// Local-only presentation hint; not a lease, authorization, or motion request.
public readonly record struct AssistantContextRefreshHint(Guid SessionId, bool Pending, long? LeaseExpiresAtMs);

// Coarse desktop pacing; the actual Relay independently rechecks its grant,
// exact session, shared rate slot and pending state.
public sealed class AssistantContextPresentationRefresh(long startedAtMs)
{
    public const long IntervalMs=60000, LeadMs=30000;
    private long last = startedAtMs;
    private long? next = startedAtMs >= 0 && startedAtMs <= long.MaxValue-IntervalMs ? startedAtMs+IntervalMs : null;
    public Guid? TryReserve(AssistantContextRefreshHint? hint, bool optedIn, bool active, long nowMs)
    {
        if(next is not long due || nowMs<last || nowMs>long.MaxValue-IntervalMs)
        { next=null; return null; }
        last=nowMs;
        if(!optedIn||!active||nowMs<due||hint is not { } h||h.SessionId==Guid.Empty||h.Pending||
            h.LeaseExpiresAtMs is long expiry && (expiry<0||expiry>nowMs+LeadMs))return null;
        next=nowMs+IntervalMs; // consume before local POST; do not retry an uncertain request
        return h.SessionId;
    }
}

public static class AssistantContextHttp
{
    public const string Prefix = "/api/assistant-context";
}

// A selection-only reference to the last accepted observation. The retained
// timestamp is historical evidence, not a renewed lease or work-status claim.
// No operation ID, expiry extension, or authorization can be derived from it.
public sealed class AssistantContextHeldBackground
{
    internal AssistantContextHeldBackground(AssistantContextSnapshot snapshot) => Snapshot = snapshot;
    public AssistantContextSnapshot Snapshot { get; }
}

// Desktop-side validation of a locally authenticated view. It never initiates
// a query and does not let an identical poll renew a lease or revive a cleared
// generation. Call serially on the owning dispatcher.
public sealed class AssistantContextLocalObservation(Action<AssistantContextWitness>? witness = null)
{
    public const int MaxRoundTripMs = 2000;
    private Guid session, operation;
    private long generation, lastViewMs = -1, sourceExpiry;
    private long? lastClockMs;
    private DateTimeOffset lastClockUtc;
    private byte[]? exact;
    private AssistantContextLease? current;

    private AssistantContextHeldBackground? held;
    public AssistantContextHeldBackground? HeldBackground => held;
    // Separate correlation, not stored on the selection-only background.
    public AssistantContextWitnessKey? HeldWitness { get; private set; }
    private bool consumed;
    private DateTimeOffset heldObservedAtUtc;
    public void RecordSelection(AssistantContextHeldBackground? used, DateTimeOffset utc)
    {
        if(consumed || used is null || !ReferenceEquals(used,held) || HeldWitness is not { } key ||
            utc.Offset!=TimeSpan.Zero || utc<heldObservedAtUtc) return;
        consumed=true;
        AssistantContextWitness.Emit(witness,new(key,AssistantContextWitnessStage.SelectionConsumed,utc));
    }
    public AssistantContextRefreshHint? RefreshHint { get; private set; }

    // Transport failures revoke the fresh lease, not artistic continuity.
    public void Clear() { current = null; RefreshHint = null; }

    // Actual opt-out/revocation or verified changed scope invalidates the
    // retained background; it cannot later be revived by an old generation.
    public void ClearBackground() { Clear(); held = null; HeldWitness=null; consumed=false; }

    private bool Clock(long nowMs, DateTimeOffset utc)
    {
        if (nowMs < 0 || nowMs > long.MaxValue - 300000 || utc.Offset != TimeSpan.Zero ||
            lastClockMs is long previous && (nowMs < previous || utc < lastClockUtc ||
                Math.Abs((utc - lastClockUtc).TotalMilliseconds - (nowMs - previous)) > AssistantContextCache.MaxClockDriftMs))
        { Clear(); return false; }
        lastClockMs = nowMs;
        lastClockUtc = utc;
        return true;
    }

    public bool Observe(AssistantContextLocalView? view, long sentMs, DateTimeOffset sentUtc,
        long receivedMs, DateTimeOffset receivedUtc)
    {
        RefreshHint=null;
        if (!Clock(receivedMs, receivedUtc) || view is null || sentMs < 0 || receivedMs < sentMs ||
            receivedMs - sentMs > MaxRoundTripMs || sentUtc.Offset != TimeSpan.Zero || receivedUtc < sentUtc ||
            Math.Abs((receivedUtc - sentUtc).TotalMilliseconds - (receivedMs - sentMs)) > AssistantContextCache.MaxClockDriftMs ||
            view.ObservedAtUtc.Offset != TimeSpan.Zero || view.ObservedAtMs < sentMs || view.ObservedAtMs > receivedMs ||
            view.ObservedAtUtc < sentUtc || view.ObservedAtUtc > receivedUtc || view.ObservedAtMs < lastViewMs)
        { Clear(); return false; }
        long previousView = lastViewMs;
        lastViewMs = view.ObservedAtMs;
        if (!view.Enabled) { ClearBackground(); return false; }
        if (view.SessionId is not Guid nextSession || nextSession == Guid.Empty)
        { Clear(); return false; }
        if (nextSession != session)
        {
            if (session != Guid.Empty && view.ObservedAtMs <= previousView) { Clear(); return false; }
            ClearBackground();
            session = nextSession; operation = Guid.Empty; generation = 0; exact = null; current = null;
        }
        if (view.Lease is null)
        {
            Clear(); RefreshHint=new(nextSession,view.PendingOperationId.HasValue,null);
            return false;
        }
        if (view.Lease is not { } lease || lease.OperationId == Guid.Empty || lease.SnapshotJson is null ||
            !AssistantContextCodec.TryParse(lease.SnapshotJson, out var snapshot) || snapshot is null ||
            snapshot.ObservedAtUtc > view.ObservedAtUtc || lease.ExpiresAtMs <= receivedMs ||
            lease.ExpiresAtMs > view.ObservedAtMs + 1000L * snapshot.ValidForSeconds)
        { Clear(); return false; }
        var utcRemaining = (snapshot.ObservedAtUtc.AddSeconds(snapshot.ValidForSeconds) - receivedUtc).TotalMilliseconds;
        if (utcRemaining <= 0) { Clear(); return false; }
        var expiry = Math.Min(lease.ExpiresAtMs, receivedMs + (long)Math.Floor(utcRemaining));
        if (expiry <= receivedMs) { Clear(); return false; }
        if (snapshot.Generation < generation || snapshot.Generation == generation &&
            (operation != lease.OperationId || exact is null || !lease.SnapshotJson.AsSpan().SequenceEqual(exact) ||
             sourceExpiry != lease.ExpiresAtMs))
        { Clear(); return false; }
        if (snapshot.Generation == generation)
        {
            // Same bytes, same generation, same source deadline. A clock
            // observation may shorten the local lease, never extend it.
            if (current is null || receivedMs >= current.ExpiresAtMs) { Clear(); return false; }
            if (expiry < current.ExpiresAtMs) current = new(snapshot, expiry);
            RefreshHint=new(nextSession,view.PendingOperationId.HasValue,current.ExpiresAtMs);
            return true;
        }
        generation = snapshot.Generation; operation = lease.OperationId; sourceExpiry = lease.ExpiresAtMs;
        exact = (byte[])lease.SnapshotJson.Clone(); current = new(snapshot, expiry);
        held = new(snapshot);
        HeldWitness=new(nextSession,operation,generation);
        heldObservedAtUtc=receivedUtc; consumed=false;
        AssistantContextWitness.Emit(witness,new(HeldWitness.Value,AssistantContextWitnessStage.DesktopObserved,receivedUtc));
        RefreshHint=new(nextSession,view.PendingOperationId.HasValue,expiry);
        return true;
    }

    public AssistantContextLease? Current(long nowMs, DateTimeOffset utc)
    {
        if (!Clock(nowMs, utc) || current is not null &&
            (nowMs >= current.ExpiresAtMs || utc >= current.Snapshot.ObservedAtUtc.AddSeconds(current.Snapshot.ValidForSeconds)))
            Clear();
        return current;
    }
}
