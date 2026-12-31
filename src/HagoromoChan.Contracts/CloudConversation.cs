namespace HagoromoChan.Contracts;

// Opaque, externally verified identity. Display names and connection instance
// IDs are deliberately not part of the conversation's identity.
public sealed record CloudConversationIdentity(string Provider, string AccountScope, string ConversationId);

public sealed record CloudConversationMetadata(
    CloudConversationIdentity Identity,
    string Kind,
    string? Title,
    bool ProjectKnown,
    string? ProjectId,
    string? ProjectName,
    DateTimeOffset SourceUpdatedAt,
    DateTimeOffset? LatestMessageAt,
    string? LatestExcerpt,
    // A project resource can be renamed without changing its conversations'
    // provider revisions. Independent authoritative project-name revision.
    DateTimeOffset? ProjectNameUpdatedAt = null,
    // Independent title observation; a different timestamp is useful display
    // evidence but does not change the list row's conversation revision.
    DateTimeOffset? TitleSourceUpdatedAt = null,
    // Local-only comparison against an independently observed list revision.
    // A legacy cache may have promoted a title revision to the whole row.
    DateTimeOffset? TitleComparisonUpdatedAt = null,
    // Independent authoritative title check tied to exactly one observed
    // catalog revision. The actual title source revision remains unchanged.
    DateTimeOffset? TitleVerifiedForListUpdatedAt = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool TitleVersionUnverified => Title is not null && TitleSourceUpdatedAt is { } observed && observed != (TitleComparisonUpdatedAt ?? SourceUpdatedAt);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool TitleUnverified => TitleVersionUnverified && TitleVerifiedForListUpdatedAt != (TitleComparisonUpdatedAt ?? SourceUpdatedAt);
}

public sealed record CloudConversationThread(string ThreadId, CloudConversationMetadata Metadata);

public sealed record CloudHistoryEntry(
    string SourceMessageId,
    string Role,
    string Text,
    DateTimeOffset CreatedAt,
    DateTimeOffset SourceUpdatedAt,
    long? SourceOrder,
    bool BodyComplete,
    bool FinalAssistantAnswer,
    // null retains the existing contract (user, or verified final assistant).
    // false means the provider does not expose finality; true + assistant
    // FinalAssistantAnswer=false means explicitly observed non-final output.
    bool? FinalityKnown = null,
    string? BodyPreview = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasCompleteFinalAnswer => BodyComplete && Role == "assistant" && FinalAssistantAnswer;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLegacyComplete => BodyComplete && (Role == "user" || FinalAssistantAnswer);
}

public sealed record CloudCachedMessage(
    string MessageId,
    string ThreadId,
    CloudHistoryEntry Entry);

public sealed record CloudHistoryCachePage(
    CloudCachedMessage[] Messages,
    string? NextBeforeMessageId,
    bool HasMoreCached);

// The reader must establish completion and authorization before it submits a
// batch. This cache receipt never asserts remote history completeness.
public sealed record CloudHistoryCacheReceipt(int Added, int Updated, int Unchanged);

public sealed record CloudConversationCatalogPage(CloudConversationMetadata[] Conversations, string? NextCursor,
    // Only a recent observation can request a new full enumeration. This
    // never declares the missing conversations deleted or fully enumerated.
    bool RequiresFullRescan = false);
public sealed record CloudConversationCatalogReceipt(
    int Pages, int Observations, int DistinctConversations, bool EnumerationComplete,
    int TitlesKnown, int LatestMessageTimesKnown, int ProjectsKnown, int MetadataComplete)
{
    // EnumerationComplete is only the exhausted provider cursor. Required
    // display metadata can still be incomplete on a discovered conversation.
    public int MetadataPending => DistinctConversations - MetadataComplete;
}

// Local read-only view state supplied by an authorized synchronization
// controller. It does not convey permission to send to the conversation.
public sealed record CloudThreadHistoryState(
    string ThreadId, bool Loading, bool HasMoreOlder, string? Notice, bool VerifiedRange = true,
    bool ReadFailed = false, bool CatalogPending = false, bool HistoryMayHaveGaps = false);

public sealed record CloudSavedHistoryRange(CloudCachedMessage[] Messages, string? PreviousNextOlderCursor,
    bool PreviouslyExhausted, bool HasMoreCached);

// A real persisted unread outside the current history window, not a
// synthetic message row. Only observed authorized conversations are included.
public sealed record CloudUnreadOutsideRange(string ThreadId, int Count,
    string OldestMessageId, DateTimeOffset OldestCreatedAt);

public sealed record CloudReadView(Guid? SessionId, string? Provider, string? AccountScope,
    bool CatalogRunning, bool CatalogComplete, string? CatalogNotice,
    CloudConversationThread[] Catalog, CloudCachedMessage[] History,
    CloudThreadHistoryState[] States, string[]? UnreadIds = null, long Revision = 0, int PendingRefreshCount = 0, string? RecentScanState = null,
    CloudUnreadOutsideRange[]? UnreadOutsideRange = null, bool CatalogReadFailed = false,
    CloudCachedMessage[]? BookmarkHistory = null, string[]? BookmarkUnreadIds = null);

// Local view selection: these are existing cached IDs, not provider requests.
public sealed record CloudReadViewRequest(Guid? SessionId, long? Revision, string[] BookmarkMessageIds);

public sealed record CloudReadHistoryRequest(Guid SessionId, string ThreadId, string? BeforeMessageId, bool UserInitiated = false);
public sealed record CloudReadMarkRequest(Guid SessionId, string[] MessageIds, bool Bookmark = false);

public static class CloudReadHttp
{
    public const string Prefix = "/api/cloud-conversations";
}
