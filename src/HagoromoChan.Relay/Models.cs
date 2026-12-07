using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

public sealed record Subscription(string Id, string CallbackUrl, string Secret, DateTimeOffset RefreshBefore)
{
    public int? BodyRetrievalProtocol { get; init; }
    public int? AttachmentReceiveProtocol { get; init; }
}

public sealed record PendingDelivery(
    string EventId,
    ChatMessage Message,
    Subscription Subscription,
    int Attempts,
    IReadOnlyList<ChatMessage> Context,
    int Generation = 0,
    bool AllowBodyReference = false)
{
    public IReadOnlyList<string> AttachmentIds { get; init; } = [];
}

public sealed class ConflictException(string message) : Exception(message);

public sealed class ValidationException(string message) : Exception(message);
