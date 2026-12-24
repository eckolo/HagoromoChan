using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

public sealed record CloudReaderOperation(Guid RequestId, string Provider, string AccountScope,
    string Kind, CloudConversationIdentity? Identity, string? Cursor, DateTimeOffset ExpiresAt,
    int? HistoryEvidenceVersion = null);

public sealed record CloudReaderOutcome(CloudReaderOperation Operation, string State,
    CloudConversationCatalogPage? Catalog, CloudReaderHistoryPage? History);

// One mailbox belongs to one separately authenticated reader connection.
// The host must establish the reader identity and control access to Pending
// and Complete; neither the normal Dot subscription nor local view API is
// an authentication source. This class has no external transport by itself.
public sealed class CloudReaderMailbox : IAuthorizedCloudReader, IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, Pending> pending = [];
    private readonly TimeProvider time;
    private readonly TimeSpan lifetime;
    private bool disposed;

    private sealed class Pending(CloudReaderOperation operation, CancellationToken cancellationToken)
    {
        public CloudReaderOperation Operation { get; } = operation;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public TaskCompletionSource<CloudReaderOutcome> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CloudReaderOutcome? Result { get; set; }
    }

    public string Provider { get; }
    public string AccountScope { get; }

    public CloudReaderMailbox(string provider, string accountScope, TimeProvider? timeProvider = null,
        TimeSpan? requestLifetime = null)
    {
        if (provider != "chatgpt" || string.IsNullOrWhiteSpace(accountScope) || accountScope.Length > 512 ||
            accountScope != accountScope.Trim() || accountScope.Any(char.IsControl))
            throw new ValidationException("Cloud reader principal is invalid.");
        Provider = provider;
        AccountScope = accountScope;
        time = timeProvider ?? TimeProvider.System;
        lifetime = requestLifetime ?? TimeSpan.FromMinutes(2);
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(nameof(requestLifetime));
    }

    public async Task<CloudConversationCatalogPage> ReadPageAsync(string? cursor, CancellationToken cancellationToken)
    {
        var result = await RequestAsync("catalog", null, cursor, cancellationToken);
        return result.Catalog!;
    }

    public async Task<CloudConversationCatalogPage> ReadRecentPageAsync(string? cursor,
        CancellationToken cancellationToken)
    {
        var result = await RequestAsync("catalog_recent", null, cursor, cancellationToken);
        return result.Catalog!;
    }

    public async Task<CloudReaderHistoryPage> ReadHistoryAsync(CloudConversationIdentity identity,
        string? beforeCursor, CancellationToken cancellationToken)
    {
        if (identity is null || identity.Provider != Provider || identity.AccountScope != AccountScope ||
            string.IsNullOrWhiteSpace(identity.ConversationId))
            throw new ValidationException("History request is outside the verified reader scope.");
        var result = await RequestAsync("history", identity, beforeCursor, cancellationToken);
        return result.History!;
    }

    private async Task<CloudReaderOutcome> RequestAsync(string kind, CloudConversationIdentity? identity,
        string? cursor, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (cursor is { Length: < 1 or > 8192 }) throw new ValidationException("Invalid reader cursor.");
        Pending item;
        lock (gate)
        {
            RequireActive();
            Expire();
            // Bounded independently of request completion. Completed IDs
            // remain briefly to identify exact duplicates without reapplying.
            if (pending.Count >= 64)
            {
                var oldestCompleted = pending.Values.Where(p => p.Result is not null)
                    .OrderBy(p => p.Operation.ExpiresAt).FirstOrDefault();
                if (oldestCompleted is not null) pending.Remove(oldestCompleted.Operation.RequestId);
                else throw new IOException("Cloud reader mailbox is full.");
            }
            var operation = new CloudReaderOperation(Guid.NewGuid(), Provider, AccountScope, kind,
                identity, cursor, time.GetUtcNow() + lifetime, kind == "history" ? 2 : null);
            item = new(operation, cancellationToken);
            pending.Add(operation.RequestId, item);
        }
        try
        {
            var result = await item.Completion.Task.WaitAsync(lifetime, time, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return result.State switch
            {
                "available" => result,
                "not_authorized" => throw new UnauthorizedAccessException("Reader authorization was revoked."),
                _ => throw new IOException("Cloud read was unavailable.")
            };
        }
        finally
        {
            lock (gate)
            {
                // A response after cancellation/timeout cannot create a
                // completed operation. Retain only a result already accepted.
                if (item.Result is null) pending.Remove(item.Operation.RequestId);
            }
        }
    }

    public CloudReaderOperation[] PendingOperations()
    {
        lock (gate)
        {
            RequireActive();
            Expire();
            return pending.Values.Where(p => p.Result is null).Select(p => p.Operation)
                .OrderBy(p => p.ExpiresAt).ThenBy(p => p.RequestId).ToArray();
        }
    }

    public bool Complete(CloudReaderOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        lock (gate)
        {
            RequireActive();
            Expire();
            if (outcome.Operation is null || !pending.TryGetValue(outcome.Operation.RequestId, out var item))
                throw new KeyNotFoundException("Unknown or expired reader operation.");
            if (item.Result is null && item.CancellationToken.IsCancellationRequested)
                throw new KeyNotFoundException("Reader operation was cancelled.");
            if (item.Operation != outcome.Operation)
                throw new ValidationException("Reader response does not match the exact operation.");
            var frozen = ValidateAndCopy(outcome);
            if (item.Result is { } prior)
            {
                if (!Same(prior, frozen)) throw new ConflictException("Reader operation result changed.");
                return false; // exact duplicate, no new completion
            }
            item.Result = frozen;
            item.Completion.TrySetResult(frozen);
            if (frozen.State == "not_authorized") Dispose();
            return true;
        }
    }

    private CloudReaderOutcome ValidateAndCopy(CloudReaderOutcome result)
    {
        if (result.State is "not_authorized" or "unavailable")
        {
            if (result.Catalog is not null || result.History is not null)
                throw new ValidationException("Unavailable reader may not include unverified records.");
            return result;
        }
        if (result.State != "available") throw new ValidationException("Unknown reader outcome.");
        var op = result.Operation;
        if (op.Kind is "catalog" or "catalog_recent" && result.Catalog is { Conversations: { Length: <= 100 } } catalog &&
            result.History is null && ValidCursor(catalog.NextCursor) &&
            catalog.Conversations.All(m => m?.Identity is { } id &&
                id.Provider == Provider && id.AccountScope == AccountScope))
            return result with { Catalog = catalog with { Conversations = catalog.Conversations.ToArray() } };
        if (op.Kind == "history" && result.History is { Entries: { Length: <= 100 } } history &&
            result.Catalog is null && history.Identity == op.Identity && history.RequestedCursor == op.Cursor &&
            ValidCursor(history.NextOlderCursor) && history.Entries.All(e => e is not null))
        {
            foreach (var entry in history.Entries) ChatStore.ValidateCloudHistory(entry);
            return result with { History = history with { Entries = history.Entries.ToArray() } };
        }
        throw new ValidationException("Invalid scoped reader payload.");
    }

    private static bool ValidCursor(string? cursor) => cursor is null || cursor.Length is >= 1 and <= 8192;

    private static bool Same(CloudReaderOutcome prior, CloudReaderOutcome next) =>
        prior.Operation == next.Operation && prior.State == next.State &&
        (prior.Catalog is null ? next.Catalog is null : next.Catalog is { } catalog &&
            prior.Catalog.NextCursor == catalog.NextCursor &&
            prior.Catalog.Conversations.SequenceEqual(catalog.Conversations)) &&
        (prior.History is null ? next.History is null : next.History is { } history &&
            prior.History.Identity == history.Identity && prior.History.RequestedCursor == history.RequestedCursor &&
            prior.History.NextOlderCursor == history.NextOlderCursor &&
            prior.History.Entries.SequenceEqual(history.Entries));

    private void RequireActive()
    {
        if (disposed) throw new UnauthorizedAccessException("Cloud reader connection has been revoked.");
    }

    private void Expire()
    {
        var now = time.GetUtcNow();
        foreach (var (id, item) in pending.Where(p => p.Value.Operation.ExpiresAt <= now).ToArray())
        {
            pending.Remove(id);
            if (item.Result is null) item.Completion.TrySetException(new TimeoutException("Cloud reader request expired."));
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            foreach (var item in pending.Values)
                if (item.Result is null) item.Completion.TrySetException(
                    new UnauthorizedAccessException("Cloud reader connection has been revoked."));
            pending.Clear();
        }
    }
}
