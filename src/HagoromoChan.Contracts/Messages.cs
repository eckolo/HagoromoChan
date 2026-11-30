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
}

public sealed record SendMessageRequest(string RequestId, string Text, string? InReplyTo)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ThreadDestination? Thread { get; init; }
}

// Null destination keeps the established unthreaded wire format.
public sealed record ThreadDestination(bool StartNew, string? ThreadId);
public sealed record ThreadMembership(string ThreadId, long Position);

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
    string? LastError);

public sealed record ApiError(string Error);
