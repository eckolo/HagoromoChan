namespace HagoromoChan.Contracts;

// Local-only evidence. No provider bodies, account scope, titles or cursors.
// A running entry is a sampling observation, not a promise of future work.
public sealed record CloudReaderActivityEntry(Guid OperationId, string? ThreadId,
    DateTimeOffset StartedAt, DateTimeOffset OperationExpiresAt, long ElapsedMs = 0);

public sealed record CloudReaderActivitySnapshot(string Actor, int Version, Guid? SessionId,
    long Sequence, DateTimeOffset ObservedAt, DateTimeOffset? AuthorityExpiresAt,
    CloudReaderActivityEntry[] Running)
{
    public const string LocalActor = "authorized-local-cloud-reader";
    public const int ProtocolVersion = 1;
}
