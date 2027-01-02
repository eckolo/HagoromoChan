using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

internal sealed record AssistantContextWake(Guid SessionId, Guid OperationId);
internal sealed record AssistantContextPending(Guid SessionId, Guid OperationId, DateTimeOffset DeadlineUtc);

// Separate volatile mailbox. The local grant is an opaque activation epoch,
// never a permission inferred from an event or tool call. No ChatStore access.
internal sealed class AssistantContextExchange(Func<Guid?> localGrant,
    Func<(long MonotonicMs, DateTimeOffset Utc)> clock, Action<AssistantContextWitness>? witness = null)
{
    private readonly object gate = new();
    private readonly AssistantContextCache cache = new();
    private Guid? boundGrant, deniedGrant;
    private Subscription? registration;
    private Guid session;
    private AssistantContextPending? pending;
    private long deadlineMs;
    private Guid lastCompleted;
    private string? lastState;
    private Guid leaseOperation;
    private byte[]? leaseJson;
    private long? lastMs;
    private DateTimeOffset lastUtc;

    private void Clear()
    {
        registration = null; boundGrant = null; session = Guid.Empty; pending = null;
        lastCompleted = Guid.Empty; lastState = null; lastMs = null; leaseOperation = Guid.Empty; leaseJson = null; cache.Stop();
    }

    private bool Check()
    {
        var (ms, utc) = clock();
        if (boundGrant is null || localGrant() != boundGrant || registration is null ||
            utc >= registration.RefreshBefore || utc.Offset != TimeSpan.Zero || ms < 0 ||
            ms > long.MaxValue - AssistantContextCache.MaxRequestMs - 300000 ||
            lastMs is long previous && (ms < previous || utc < lastUtc ||
                Math.Abs((utc - lastUtc).TotalMilliseconds - (ms - previous)) > AssistantContextCache.MaxClockDriftMs))
        { Clear(); return false; }
        lastMs = ms; lastUtc = utc;
        if (pending is not null && (ms >= deadlineMs || utc >= pending.DeadlineUtc))
        {
            cache.Cancel(session, pending.OperationId, ms, utc);
            leaseOperation = Guid.Empty; leaseJson = null; pending = null;
        }
        return true;
    }

    public Guid? CurrentGrant()
    {
        lock (gate)
        {
            return localGrant() is Guid value && value != Guid.Empty && value != deniedGrant ? value : null;
        }
    }

    // Must only be called after independent webhook verification, with the
    // exact locally authorized epoch captured BEFORE verification.
    public bool RegisterVerified(Guid grant, Subscription verified)
    {
        lock (gate)
        {
            if (grant == Guid.Empty || CurrentGrant() != grant || verified.RefreshBefore <= clock().Utc)
                return false;
            Clear();
            boundGrant = grant; registration = verified; session = Guid.NewGuid();
            cache.StartSession(session);
            return Check();
        }
    }

    public void Remove(string id)
    {
        lock (gate) { if (registration?.Id == id) Clear(); }
    }

    public void Disable()
    {
        lock (gate) Clear();
    }

    // Dispatch at most once. An ambiguous transport failure is not a license
    // to replay a wake; an exact late response may still arrive before expiry.
    public async Task<AssistantContextWake?> RequestAsync(
        Func<Subscription, AssistantContextWake, CancellationToken, Task> send, CancellationToken token, Guid? expectedSession = null, long? reservedAtMs = null)
    {
        AssistantContextWake wake;
        Task dispatch;
        lock (gate)
        {
            if (token.IsCancellationRequested || !Check() || pending is not null ||
                expectedSession is Guid expected && expected != session) return null;
            var (ms, utc) = clock();
            // The service reservation is the operation origin. Never grant a
            // second full window at dispatch; authorization can shorten it.
            long started = reservedAtMs ?? ms;
            if (started < 0 || started > ms || ms - started >= AssistantContextCache.ReplyWindowMs) return null;
            long remaining = AssistantContextCache.ReplyWindowMs - (ms - started);
            remaining = Math.Min(remaining, (long)Math.Floor((registration!.RefreshBefore - utc).TotalMilliseconds));
            if (remaining <= 0) return null;
            wake = new(session, Guid.NewGuid());
            if (!cache.TryBegin(session, wake.OperationId, ms, utc, (int)remaining)) return null;
            pending = new(session, wake.OperationId, utc.AddMilliseconds(remaining)); deadlineMs = ms + remaining;
            lastCompleted = Guid.Empty; lastState = null;
            try { dispatch = send(registration!, wake, token); }
            catch (WebhookDeliveryException failure) { DispatchFailure(wake, failure); return wake; }
        }
        try { await dispatch; }
        catch (WebhookDeliveryException failure) { DispatchFailure(wake, failure); }
        catch (OperationCanceledException) { }
        return wake;
    }

    private void DispatchFailure(AssistantContextWake wake, WebhookDeliveryException failure)
    {
        // Only a confirmed callback authorization/expiry failure closes this
        // session. A timeout or transient failure is an uncertain delivery.
        if (failure.StatusCode is not (401 or 403 or 410)) return;
        lock (gate)
        {
            if (session == wake.SessionId && pending?.OperationId == wake.OperationId)
                Clear();
        }
    }

    public AssistantContextPending? Get(Guid requestedSession, Guid operation)
    {
        lock (gate)
            return Check() && pending is { } p && p.SessionId == requestedSession &&
                p.OperationId == operation ? p : null;
    }

    public AssistantContextReceipt Complete(Guid requestedSession, Guid operation, string state, byte[]? json)
    {
        lock (gate)
        {
            if (!Check()) return AssistantContextReceipt.Unmatched;
            if (requestedSession != session || operation == Guid.Empty ||
                (pending?.OperationId != operation && lastCompleted != operation))
                return AssistantContextReceipt.Unmatched;
            if (state is not ("available" or "unavailable" or "not_authorized") ||
                (state == "available") != (json is not null) ||
                json?.Length > AssistantContextCodec.MaxBytes)
                return AssistantContextReceipt.Invalid;
            var (ms, utc) = clock();
            if (lastCompleted == operation)
            {
                if (lastState != state)
                { cache.InvalidateCurrent(); leaseOperation = Guid.Empty; leaseJson = null; return AssistantContextReceipt.Conflict; }
                if (state != "available") return AssistantContextReceipt.Duplicate;
                var duplicate = cache.Accept(session, operation, json!, ms, utc);
                if (duplicate != AssistantContextReceipt.Duplicate) { leaseOperation = Guid.Empty; leaseJson = null; }
                return duplicate;
            }
            pending = null;
            if (state == "available")
            {
                var receipt = cache.Accept(session, operation, json!, ms, utc);
                if (receipt == AssistantContextReceipt.Accepted)
                {
                    lastCompleted = operation; lastState = state; leaseOperation = operation; leaseJson = (byte[])json!.Clone();
                    // The exact live cache accepted the bytes. Historical
                    // observation is queued separately; duplicates never renew it.
                    if(cache.Current(ms,utc) is { } accepted)
                        AssistantContextWitness.Emit(witness,new(new(session,operation,accepted.Snapshot.Generation),
                            AssistantContextWitnessStage.RelayAccepted,utc));
                }
                else { leaseOperation = Guid.Empty; leaseJson = null; }
                return receipt;
            }
            leaseOperation = Guid.Empty; leaseJson = null;
            if (!cache.Cancel(session, operation, ms, utc)) return AssistantContextReceipt.Stale;
            if (state == "not_authorized") { deniedGrant = boundGrant; Clear(); return AssistantContextReceipt.Accepted; }
            lastCompleted = operation; lastState = state;
            return AssistantContextReceipt.Accepted;
        }
    }

    public AssistantContextLocalView LocalView()
    {
        lock (gate)
        {
            var active = Check();
            var (ms, utc) = clock();
            var enabled = CurrentGrant().HasValue;
            if (!enabled) { Clear(); return new(false, null, null, ms, utc, null); }
            var current = active ? cache.Current(ms, utc) : null;
            if (current is null) { leaseOperation = Guid.Empty; leaseJson = null; }
            var lease = current is not null && leaseJson is not null && leaseOperation != Guid.Empty
                ? new AssistantContextLocalLease(leaseOperation, current.ExpiresAtMs, (byte[])leaseJson.Clone()) : null;
            return new(enabled, active ? session : null, active ? pending?.OperationId : null,
                ms, utc, lease);
        }
    }

    public AssistantContextLease? Current()
    {
        lock (gate)
        {
            if (!Check()) return null;
            var (ms, utc) = clock();
            return cache.Current(ms, utc);
        }
    }
}
