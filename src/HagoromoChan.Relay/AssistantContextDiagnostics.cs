namespace HagoromoChan.Relay;

// Bounded, in-memory observation of the actual branch decisions only.
// This is a separate authenticated local diagnostic; it never provides
// authority, sends a wake, exposes an identifier, or retains message data.
internal enum ContextSubscriptionDiagnostic { Attempted, Verified, VerificationFailed, Invalid, GrantRejected, UnsubscribeUnmatched }
internal enum ContextRemovalDiagnostic { Replaced, Unsubscribed, GrantChanged, Expired, InvalidClock, CallbackAuthorizationLost, NotAuthorized, Disabled }
internal enum ContextAutomaticDiagnostic { Attempted, Busy, NoSession, WrongSession, Cancelled, Throttled, Pending, TrialConsumed, SessionQuiet, NotOptedIn, PresentationInactive, NotDue, Reserved, NotDispatched, WakeReturned, Exception }
internal enum ContextDispatchDiagnostic { Started, CallbackReturned, CallbackFailed, Cancelled, UnknownFailure }
internal enum ContextReadDiagnostic { Matched, Mismatched, NoSession, NoPending, Expired }
internal enum ContextCompletionDiagnostic { PendingExpired, Available, Unavailable, NotAuthorized, Rejected }

internal sealed record ContextDiagnosticEvent(string Outcome, DateTimeOffset Utc, int? HttpStatus = null, string? Origin = null);
internal sealed record AssistantContextDiagnosticHistory(
    int SubscriptionAttempts, DateTimeOffset? LastVerifiedUtc, ContextDiagnosticEvent? Subscription,
    ContextDiagnosticEvent? Removal, int AutomaticAttempts, ContextDiagnosticEvent? Automatic,
    int DispatchAttempts, ContextDiagnosticEvent? Dispatch, ContextDiagnosticEvent? Completion, ContextDiagnosticEvent? Read);

// Separate lock; call sites never acquire exchange/service locks from inside
// this object. Historical evidence is retained after unsubscribe for the SAME
// local grant only; a revoked or replaced grant clears it.
internal sealed class AssistantContextDiagnostics
{
    private readonly object gate = new();
    private Guid? scope;
    private int subscriptionAttempts, automaticAttempts, dispatchAttempts;
    private DateTimeOffset? lastVerifiedUtc;
    private ContextDiagnosticEvent? subscription, removal, automatic, dispatch, completion, read;

    public void ObserveScope(Guid? active)
    {
        lock(gate)
        {
            if(scope == active) return;
            scope=active;
            subscriptionAttempts=automaticAttempts=dispatchAttempts=0;
            lastVerifiedUtc=null;subscription=removal=automatic=dispatch=completion=read=null;
        }
    }

    private static int Increment(int n) => n==int.MaxValue?n:n+1;
    private static int? Status(int? status) => status is >=100 and <=599?status:null;
    public void Subscription(ContextSubscriptionDiagnostic outcome, DateTimeOffset utc,int? status=null)
    {
        lock(gate)
        {
            if(scope is null)return;
            if(outcome==ContextSubscriptionDiagnostic.Attempted)subscriptionAttempts=Increment(subscriptionAttempts);
            if(outcome==ContextSubscriptionDiagnostic.Verified)lastVerifiedUtc=utc;
            subscription=new(outcome.ToString(),utc,Status(status));
        }
    }
    public void Removal(ContextRemovalDiagnostic outcome,DateTimeOffset utc)
    { lock(gate) { if(scope is not null)removal=new(outcome.ToString(),utc); } }
    public void Automatic(ContextAutomaticDiagnostic outcome,DateTimeOffset utc,bool attempted=false)
    {
        lock(gate)
        {
            if(scope is null)return;
            if(attempted)automaticAttempts=Increment(automaticAttempts);
            automatic=new(outcome.ToString(),utc);
        }
    }
    public void Dispatch(ContextDispatchDiagnostic outcome,DateTimeOffset utc,bool isAutomatic,int? status=null)
    {
        lock(gate)
        {
            if(scope is null)return;
            if(outcome==ContextDispatchDiagnostic.Started)dispatchAttempts=Increment(dispatchAttempts);
            dispatch=new(outcome.ToString(),utc,Status(status),isAutomatic?"automatic":"manual");
        }
    }
    public void Read(ContextReadDiagnostic outcome,DateTimeOffset utc)
    { lock(gate) { if(scope is not null)read=new(outcome.ToString(),utc); } }
    public void Completion(ContextCompletionDiagnostic outcome,DateTimeOffset utc)
    { lock(gate) { if(scope is not null)completion=new(outcome.ToString(),utc); } }
    public AssistantContextDiagnosticHistory? Snapshot()
    {
        lock(gate) return scope is null?null:new(subscriptionAttempts,lastVerifiedUtc,subscription,removal,
            automaticAttempts,automatic,dispatchAttempts,dispatch,completion,read);
    }
}
