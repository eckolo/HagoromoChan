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
}

public sealed record SendMessageRequest(string RequestId, string Text, string? InReplyTo)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ThreadDestination? Thread { get; init; }
}

// Null destination keeps the established unthreaded wire format.
public sealed record ThreadDestination(bool StartNew, string? ThreadId);
public sealed record ThreadMembership(string ThreadId, long Position);

public sealed record MessagePage(IReadOnlyList<ChatMessage> Messages, long NextCursor, bool HasMore);

public sealed record RelayStatus(
    string ChannelId,
    bool Subscribed,
    DateTimeOffset? SubscriptionExpiresAt,
    int QueuedCount,
    int AwaitingReplyCount,
    string? LastError);

public sealed record ApiError(string Error);
