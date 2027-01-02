using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

internal sealed record AssistantContextWake(Guid SessionId, Guid OperationId);
internal sealed record AssistantContextPending(Guid SessionId, Guid OperationId, DateTimeOffset DeadlineUtc);

// Separate volatile mailbox. The local grant is an opaque activation epoch,
// never a permission inferred from an event or tool call. No ChatStore access.
internal sealed class AssistantContextExchange(Func<Guid?> localGrant,
    Func<(long MonotonicMs, DateTimeOffset Utc)> clock)
{
    // Diagnostic candidate: a bounded cloud wake may queue behind other work.
    // Keep the existing cache ceiling, freshness and shared request floor.
    internal const int ResponseWindowMs = AssistantContextCache.MaxRequestMs;
    private readonly object gate = new();
    public AssistantContextDiagnostics Diagnostics { get; } = new();
    private long? verifiedAtMs;
    private readonly AssistantContextCache cache = new();
    private Guid? boundGrant, deniedGrant;
    private Subscription? registration;
    private Guid session;
    private AssistantContextPending? pending;
    private long deadlineMs;
    private Guid lastCompleted, lastExpired;
    private string? lastState;
    private Guid leaseOperation;
    private byte[]? leaseJson;
    private long? lastMs;
    private DateTimeOffset lastUtc;

    private void Clear(ContextRemovalDiagnostic? reason = null)
    {
        if(reason is { } observed && registration is not null)Diagnostics.Removal(observed,clock().Utc);
        verifiedAtMs=null;
        registration = null; boundGrant = null; session = Guid.Empty; pending = null;
        lastCompleted = lastExpired = Guid.Empty; lastState = null; lastMs = null; leaseOperation = Guid.Empty; leaseJson = null; cache.Stop();
    }

    private bool Check()
    {
        var (ms, utc) = clock();
        if (boundGrant is null || registration is null) { Clear(); return false; }
        if (localGrant() != boundGrant) { Clear(ContextRemovalDiagnostic.GrantChanged); return false; }
        if (utc >= registration.RefreshBefore) { Clear(ContextRemovalDiagnostic.Expired); return false; }
        if (utc.Offset != TimeSpan.Zero || ms < 0 ||
            ms > long.MaxValue - AssistantContextCache.MaxRequestMs - 300000 ||
            lastMs is long previous && (ms < previous || utc < lastUtc ||
                Math.Abs((utc - lastUtc).TotalMilliseconds - (ms - previous)) > AssistantContextCache.MaxClockDriftMs))
        { Clear(ContextRemovalDiagnostic.InvalidClock); return false; }
        lastMs = ms; lastUtc = utc;
        if (pending is not null && (ms >= deadlineMs || utc >= pending.DeadlineUtc))
        {
            lastExpired = pending.OperationId;
            Diagnostics.Completion(ContextCompletionDiagnostic.PendingExpired,utc);
            cache.Cancel(session, pending.OperationId, ms, utc);
            leaseOperation = Guid.Empty; leaseJson = null; pending = null;
        }
        return true;
    }

    public Guid? CurrentGrant()
    {
        lock (gate)
        {
            var current=localGrant() is Guid value && value != Guid.Empty && value != deniedGrant ? (Guid?)value : null;
            Diagnostics.ObserveScope(current);
            return current;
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
            Clear(ContextRemovalDiagnostic.Replaced);
            boundGrant = grant; registration = verified; session = Guid.NewGuid();
            cache.StartSession(session);
            bool accepted=Check();
            if(accepted)
            { verifiedAtMs=clock().MonotonicMs; Diagnostics.Subscription(ContextSubscriptionDiagnostic.Verified,clock().Utc); }
            return accepted;
        }
    }

    public void Remove(string id)
    {
        lock (gate)
        {
            if(registration?.Id==id)Clear(ContextRemovalDiagnostic.Unsubscribed);
            else Diagnostics.Subscription(ContextSubscriptionDiagnostic.UnsubscribeUnmatched,clock().Utc);
        }
    }

    public void Disable()
    {
        lock (gate) Clear(ContextRemovalDiagnostic.Disabled);
    }

    // Age of THAT verified scope only. No new authorization or wake.
    public long? VerifiedAgeMs(Guid requestedSession)
    {
        lock(gate)
        {
            if(!Check()||session!=requestedSession||verifiedAtMs is not long registered)return null;
            var current=clock().MonotonicMs;
            return current>=registered?current-registered:null;
        }
    }

    // Dispatch at most once. An ambiguous transport failure is not a license
    // to replay a wake; an exact late response may still arrive before expiry.
    public async Task<AssistantContextWake?> RequestAsync(
        Func<Subscription, AssistantContextWake, CancellationToken, Task> send, CancellationToken token, Guid? expectedSession = null,bool automatic=false, long? reservationDeadlineMs=null)
    {
        AssistantContextWake wake;
        Task dispatch;
        lock (gate)
        {
            if (token.IsCancellationRequested || !Check() || pending is not null ||
                expectedSession is Guid expected && expected != session) return null;
            var (ms, utc) = clock();
            // The automatic reservation may precede the exchange lock. It
            // cannot acquire a second, later window during dispatch.
            int timeoutMs = reservationDeadlineMs is long reserved
                ? reserved <= ms ? 0 : (int)Math.Min(reserved-ms, ResponseWindowMs)
                : ResponseWindowMs;
            wake = new(session, Guid.NewGuid());
            if (!cache.TryBegin(session, wake.OperationId, ms, utc, timeoutMs)) return null;
            pending = new(session, wake.OperationId, utc.AddMilliseconds(timeoutMs));
            deadlineMs = ms + timeoutMs;
            lastCompleted = lastExpired = Guid.Empty; lastState = null;
            Diagnostics.Dispatch(ContextDispatchDiagnostic.Started,utc,automatic);
            try { dispatch = send(registration!, wake, token); }
            catch (WebhookDeliveryException failure) { DispatchFailure(wake, failure,automatic); return wake; }
            catch { Diagnostics.Dispatch(ContextDispatchDiagnostic.UnknownFailure,clock().Utc,automatic); throw; }
        }
        try
        {
            await dispatch;
            lock(gate) if(session==wake.SessionId)Diagnostics.Dispatch(ContextDispatchDiagnostic.CallbackReturned,clock().Utc,automatic);
        }
        catch (WebhookDeliveryException failure) { DispatchFailure(wake, failure,automatic); }
        catch (OperationCanceledException) { lock(gate) if(session==wake.SessionId)Diagnostics.Dispatch(ContextDispatchDiagnostic.Cancelled,clock().Utc,automatic); }
        catch { lock(gate) if(session==wake.SessionId)Diagnostics.Dispatch(ContextDispatchDiagnostic.UnknownFailure,clock().Utc,automatic); throw; }
        return wake;
    }

    private void DispatchFailure(AssistantContextWake wake, WebhookDeliveryException failure,bool automatic)
    {
        // Only a confirmed callback authorization/expiry failure closes this
        // session. A timeout or transient failure is an uncertain delivery.
        lock (gate)
        {
            if(session!=wake.SessionId)return;
            Diagnostics.Dispatch(ContextDispatchDiagnostic.CallbackFailed,clock().Utc,automatic,failure.StatusCode);
            if (failure.StatusCode is (401 or 403 or 410) && pending?.OperationId == wake.OperationId)
                Clear(ContextRemovalDiagnostic.CallbackAuthorizationLost);
        }
    }

    public AssistantContextPending? Get(Guid requestedSession, Guid operation)
    {
        lock (gate)
        {
            bool active = Check();
            var found = active && pending is { } p && p.SessionId == requestedSession &&
                p.OperationId == operation ? p : null;
            var outcome = !active ? ContextReadDiagnostic.NoSession :
                requestedSession != session ? ContextReadDiagnostic.Mismatched :
                found is not null ? ContextReadDiagnostic.Matched :
                operation != Guid.Empty && operation == lastExpired ? ContextReadDiagnostic.Expired :
                pending is not null ? ContextReadDiagnostic.Mismatched : ContextReadDiagnostic.NoPending;
            // Private local diagnostic only. The remote failure stays generic.
            Diagnostics.Read(outcome,clock().Utc);
            return found;
        }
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
                { lastCompleted = operation; lastState = state; leaseOperation = operation; leaseJson = (byte[])json!.Clone(); Diagnostics.Completion(ContextCompletionDiagnostic.Available,utc); }
                else { leaseOperation = Guid.Empty; leaseJson = null; Diagnostics.Completion(ContextCompletionDiagnostic.Rejected,utc); }
                return receipt;
            }
            leaseOperation = Guid.Empty; leaseJson = null;
            if (!cache.Cancel(session, operation, ms, utc)) return AssistantContextReceipt.Stale;
            if (state == "not_authorized") { Diagnostics.Completion(ContextCompletionDiagnostic.NotAuthorized,utc); deniedGrant = boundGrant; Clear(ContextRemovalDiagnostic.NotAuthorized); return AssistantContextReceipt.Accepted; }
            Diagnostics.Completion(ContextCompletionDiagnostic.Unavailable,utc);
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

    public (AssistantContextLocalView View,long? SessionAgeMs,long? PendingRemainingMs,AssistantContextDiagnosticHistory? History) DiagnosticSnapshot()
    {
        lock(gate)
        {
            var view=LocalView();
            long? age=view.SessionId is not null && verifiedAtMs is long start && view.ObservedAtMs>=start
                ?view.ObservedAtMs-start:null;
            long? remaining = pending is { } p && view.PendingOperationId == p.OperationId
                ? Math.Max(0,Math.Min(deadlineMs-view.ObservedAtMs,
                    (long)Math.Floor((p.DeadlineUtc-view.ObservedAtUtc).TotalMilliseconds))) : null;
            return (view,age,remaining,view.Enabled?Diagnostics.Snapshot():null);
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
