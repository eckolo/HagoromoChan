namespace HagoromoChan.Contracts;

// The input destination is fixed at submission, never inferred from a title or
// from the selected window when a notification arrives.
public sealed record CloudSendTarget(string ThreadId, CloudConversationIdentity Identity, string Kind);
public enum CloudSendOrigin { UserSsp, DotSent }
public enum CloudSendDelivery { Queued, Started, Accepted, Unknown, Rejected, Preparing, NotSent }
// Local pre-invocation terminal reason, never a provider receipt.
public enum CloudSendStopReason { ProviderBusy, ProviderUnavailable, BoundaryChanged }
public enum CloudSendCorrelation { Unknown, Candidate, AnswerCandidate, Ambiguous }

public sealed record CloudSendIntent(Guid RequestId, CloudSendTarget Target, string Text, CloudSendOrigin Origin);

// Captured by the authorized worker before any provider invocation. An empty
// boundary is permitted only for a provider-confirmed empty conversation.
public sealed record CloudSendBoundary(string? LatestTurnId, string[] KnownTurnIds, string[] KnownUserIds,
    bool VerifiedEmpty);

public sealed record CloudSendTurnEvidence(string TurnId, string UserId, string? UserText, bool UserTextComplete,
    bool Completed, string[] CompleteAgentIds, bool AllItemsKnown, int? AgentItemCount = null);

// Evidence is built from a validated complete newest-to-boundary traversal,
// not from the normal M05 history cache or a latest-turn timestamp.
public sealed record CloudSendObservation(CloudSendTarget Target, bool CompleteRange,
    string? ReachedBoundaryTurnId, bool ReachedVerifiedEmpty, CloudSendTurnEvidence[] NewTurns);

public sealed record CloudSendRecord(CloudSendIntent Intent, string GrantBinding, CloudSendBoundary? Boundary,
    CloudSendDelivery Delivery, CloudSendCorrelation Correlation,
    string? CandidateTurnId = null, string? CandidateUserId = null, string? CandidateAnswerId = null,
    DateTimeOffset? CreatedAt = null, DateTimeOffset? StartedAt = null, DateTimeOffset? ObservedSourceRevision = null,
    CloudSendStopReason? StopReason = null);

public sealed record CloudSendSubmitRequest(Guid ReaderSessionId, string ThreadId, Guid RequestId, string Text);
public sealed record CloudSendStatus(Guid RequestId,string ThreadId,CloudSendOrigin Origin,
    CloudSendDelivery Delivery,CloudSendCorrelation Correlation,string? CandidateUserId,
    string? CandidateAnswerId,DateTimeOffset? CreatedAt,DateTimeOffset? StartedAt,
    // Only the exact local Desktop submission, never provider history or a worker's body.
    string? LocalInputText = null, CloudSendStopReason? StopReason = null);
public sealed record CloudSendThreadView(bool Available,CloudSendStatus[] Records);
// Scope-local counts for the existing shared status window. No provider
// identity, message body or receipt detail is returned to its composer.
public sealed record CloudSendQueueSummary(bool Available,int QueuedCount,int AwaitingReplyCount,
    int CheckingCount,int UnknownCount,int AmbiguousCount,int RejectedCount)
{
    public static CloudSendQueueSummary Empty {get;}=new(false,0,0,0,0,0,0);
    public bool HasOutstanding => QueuedCount>0 || AwaitingReplyCount>0 || CheckingCount>0 ||
        UnknownCount>0 || AmbiguousCount>0 || RejectedCount>0;
}

public static class CloudSendHttp
{
    public const string Prefix="/api/cloud-sends";
}
