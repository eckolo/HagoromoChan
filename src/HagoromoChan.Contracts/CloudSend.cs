namespace HagoromoChan.Contracts;

// The input destination is fixed at submission, never inferred from a title or
// from the selected window when a notification arrives.
public sealed record CloudSendTarget(string ThreadId, CloudConversationIdentity Identity, string Kind);
public enum CloudSendOrigin { UserSsp, DotSent }
public enum CloudSendDelivery { Queued, Started, Accepted, Unknown, Rejected, Preparing }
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
    DateTimeOffset? CreatedAt = null, DateTimeOffset? StartedAt = null, DateTimeOffset? ObservedSourceRevision = null);

public sealed record CloudSendSubmitRequest(Guid ReaderSessionId, string ThreadId, Guid RequestId, string Text);
public sealed record CloudSendStatus(Guid RequestId,string ThreadId,CloudSendOrigin Origin,
    CloudSendDelivery Delivery,CloudSendCorrelation Correlation,string? CandidateUserId,
    string? CandidateAnswerId,DateTimeOffset? CreatedAt,DateTimeOffset? StartedAt);
public sealed record CloudSendThreadView(bool Available,CloudSendStatus[] Records);
public static class CloudSendHttp
{
    public const string Prefix="/api/cloud-sends";
}
