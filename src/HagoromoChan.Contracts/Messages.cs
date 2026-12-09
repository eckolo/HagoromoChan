using System.Text.Json;
using System.Text.Json.Serialization;

namespace HagoromoChan.Contracts;

public sealed record ChatMessage(
    long Sequence,
    string Id,
    string Role,
    string Text,
    string? InReplyTo,
    DateTimeOffset CreatedAt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ThreadMembership? Thread { get; init; }

    // Display metadata changes without changing the message's membership identity or position.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThreadTitle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MessageAttachment>? Attachments { get; init; }

    // Present after a move, including if the message originally had no thread.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OriginalThreadMembership? OriginalThread { get; init; }
}

public sealed record MessageAttachment(Guid Id, string Name, int Length, string Sha256);

public sealed record SendMessageRequest(string RequestId, string Text, string? InReplyTo)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AttachmentDraftReceipt? AttachmentPreparation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ThreadDestination? Thread { get; init; }
}

// Null destination keeps the established unthreaded wire format.
public sealed record AttachmentDraftReceipt(Guid SessionId, MessageAttachment[] Files);
public sealed record AttachmentPreparationReceipt(Guid Id, DateTimeOffset Expires);

public sealed record ThreadDestination(bool StartNew, string? ThreadId);
public sealed record ThreadMembership(string ThreadId, long Position);
public sealed record OriginalThreadMembership(ThreadMembership? Membership);
public sealed record ThreadMoveReceipt(long ChangeSequence, string MessageId, ThreadMembership Thread);
public sealed record ThreadChange(long ChangeSequence, string MessageId, ThreadMembership Thread,
    string Title, OriginalThreadMembership OriginalThread);
public sealed record ThreadChangePage(IReadOnlyList<ThreadChange> Changes, long NextCursor, bool HasMore);

public static class ConversationTextLimits
{
    // Old MCP receivers and the existing send route still use this limit.
    public const int LegacyCodeUnitLimit = 32_768;
    public const int LegacyHttpRequestBytes = 256 * 1024;
    public const int BodyRetrievalVersion = 1;
    public const int ExtendedHttpRequestBytes = 1024 * 1024;

    public static bool ExceedsLegacyLimit(string text) => text.Length > LegacyCodeUnitLimit;

    public static bool FitsExtendedRequest(SendMessageRequest request) =>
        request.Text.Length <= ExtendedHttpRequestBytes &&
        JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web).Length <= ExtendedHttpRequestBytes;

    public static bool CanSend(SendMessageRequest request, RelayStatus? status) =>
        !ExceedsLegacyLimit(request.Text) ||
        (status?.BodyRetrievalProtocol == BodyRetrievalVersion && FitsExtendedRequest(request));
}

public static class ConversationMessageRoutes
{
    public const string Legacy = "/api/messages";
    // Separate route: an older relay must return 404 before it can store a threaded send.
    public const string Threaded = "/api/thread-messages";

    public static string ForSend(SendMessageRequest request) => request.Thread is null ? Legacy : Threaded;
}

public sealed record MessagePage(IReadOnlyList<ChatMessage> Messages, long NextCursor, bool HasMore);

public sealed record RelayStatus(
    string ChannelId,
    bool Subscribed,
    DateTimeOffset? SubscriptionExpiresAt,
    int QueuedCount,
    int AwaitingReplyCount,
    string? LastError)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BodyRetrievalProtocol { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AttachmentReceiveProtocol { get; init; }

}

public sealed record ApiError(string Error);
