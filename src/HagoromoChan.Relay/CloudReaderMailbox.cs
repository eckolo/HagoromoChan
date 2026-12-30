using HagoromoChan.Contracts;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HagoromoChan.Relay;

public sealed record CloudReaderOperation(Guid RequestId, string Provider, string AccountScope,
    string Kind, CloudConversationIdentity? Identity, string? Cursor, DateTimeOffset ExpiresAt,
    int? HistoryEvidenceVersion = null, int? ResultChunkVersion = null, int? CatalogMetadataVersion = null, int? FullCatalogRescanVersion = null, int? TitleEvidenceVersion = null, int? HistoryGapVersion = null, int? TitleMatchVersion = null);

public sealed record CloudReaderChunkReceipt(int ReceivedBytes, int TotalBytes, bool Completed, bool FirstCompletion);

public sealed record CloudReaderOutcome(CloudReaderOperation Operation, string State,
    CloudConversationCatalogPage? Catalog, CloudReaderHistoryPage? History);

// One mailbox belongs to one separately authenticated reader connection.
// The host must establish the reader identity and control access to Pending
// and Complete; neither the normal Dot subscription nor local view API is
// an authentication source. This class has no external transport by itself.
public sealed class CloudReaderMailbox : IAuthorizedCloudReader, IDisposable
{
    // A base64url page fits in the established 256 KiB JSON-RPC envelope,
    // even with metadata; a page is not a provider history page or cursor.
    public const int ResultChunkBytes = 144 * 1024;
    public const int MaxResultBytes = 8 * 1024 * 1024;
    private const int MaxStagedBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions ResultJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false, MaxDepth = 32
    };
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
        public ResultStage? Stage { get; set; }
    }

    private sealed class ResultStage(int total, string sha256)
    {
        public byte[] Bytes { get; } = new byte[total];
        public string Sha256 { get; } = sha256;
        public int Received { get; set; }
        public Dictionary<int, int> Pages { get; } = [];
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
        // The independently scheduled reader wake can queue behind another task.
        // Keep a bounded five-minute lifetime; exact session/operation checks
        // and cancellation still apply throughout.
        lifetime = requestLifetime ?? TimeSpan.FromMinutes(5);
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

    // Coordinator-only receipts. The exact local request ID and expiry are
    // returned only after the already-established mailbox outcome validation.
    internal Task<CloudReaderOutcome> ReadInitialCatalogWithReceiptAsync(string? cursor,
        CancellationToken cancellationToken) => RequestAsync("catalog", null, cursor, cancellationToken);

    internal Task<CloudReaderOutcome> ReadExplicitHistoryWithReceiptAsync(CloudConversationIdentity identity,
        string? cursor, CancellationToken cancellationToken)
    {
        if (identity is null || identity.Provider != Provider || identity.AccountScope != AccountScope ||
            string.IsNullOrWhiteSpace(identity.ConversationId))
            throw new ValidationException("History request is outside the verified reader scope.");
        return RequestAsync("history", identity, cursor, cancellationToken);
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
                identity, cursor, time.GetUtcNow() + lifetime, kind == "history" ? 2 : null, 1,
                kind is "catalog" or "catalog_recent" ? 1 : null, kind == "catalog_recent" ? 1 : null,
                kind is "catalog" or "catalog_recent" ? 1 : null, kind == "history" ? 1 : null,
                kind is "catalog" or "catalog_recent" ? 1 : null);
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
            if (item.Stage is not null && outcome.State == "available" && item.Result is null)
                throw new ConflictException("A chunked result is already being assembled.");
            var applied = CompleteLocked(item, outcome);
            if (outcome.State != "available") item.Stage = null; // definitive abandonment
            return applied;
        }
    }

    private bool CompleteLocked(Pending item, CloudReaderOutcome outcome)
    {
        var frozen = ValidateAndCopy(outcome);
        if (item.Result is { } prior)
        {
            if (!Same(prior, frozen)) throw new ConflictException("Reader operation result changed.");
            return false;
        }
        item.Result = frozen;
        item.Completion.TrySetResult(frozen);
        if (frozen.State == "not_authorized") Dispose();
        return true;
    }

    // Only the active authorized operation may allocate a stage. The exact
    // payload is assembled in memory; no cache, watermark, or unread state
    // changes until a full digest and the same normal outcome validate.
    public CloudReaderChunkReceipt StageResult(Guid operation, int total, string sha256, int offset, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (total < 1 || total > MaxResultBytes || offset < 0 || offset > total ||
            bytes.Length < 1 || bytes.Length > ResultChunkBytes || bytes.Length > total - offset ||
            sha256 is not { Length: 64 } || sha256.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')) ||
            // Nonterminal chunks have a fixed size, bounding the page map.
            (offset % ResultChunkBytes != 0 || bytes.Length != Math.Min(ResultChunkBytes, total - offset)))
            throw new ValidationException("Invalid cloud result fragment.");
        lock (gate)
        {
            RequireActive();
            Expire();
            if (!pending.TryGetValue(operation, out var item) ||
                item.Result is null && item.CancellationToken.IsCancellationRequested)
                throw new KeyNotFoundException("Unknown, expired or cancelled cloud reader operation.");
            if (item.Operation.ResultChunkVersion != 1)
                throw new ValidationException("Chunked result is unsupported.");
            if (item.Stage is null)
            {
                if (item.Result is not null) throw new ConflictException("Reader operation already completed.");
                if (offset != 0) throw new ValidationException("Cloud result must start at zero.");
                if (pending.Values.Sum(p => (long)(p.Stage?.Bytes.Length ?? 0)) + total > MaxStagedBytes)
                    throw new ValidationException("Cloud reader staging capacity exhausted.");
                item.Stage = new(total, sha256);
            }
            var stage = item.Stage;
            if (stage.Bytes.Length != total || stage.Sha256 != sha256)
                throw new ConflictException("Cloud result fragment metadata changed.");
            if (offset < stage.Received)
            {
                if (!stage.Pages.TryGetValue(offset, out var length) || length != bytes.Length ||
                    !stage.Bytes.AsSpan(offset, length).SequenceEqual(bytes))
                    throw new ConflictException("Cloud result fragment changed.");
            }
            else
            {
                if (offset != stage.Received || item.Result is not null)
                    throw new ValidationException("Cloud result fragments must be contiguous.");
                bytes.CopyTo(stage.Bytes, offset);
                stage.Pages.Add(offset, bytes.Length);
                stage.Received += bytes.Length;
            }
            if (stage.Received != total) return new(stage.Received, total, false, false);
            if (item.Result is not null) return new(total, total, true, false);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(stage.Bytes), Convert.FromHexString(sha256)))
                throw new ValidationException("Cloud result digest does not match.");
            // Reject malformed UTF-8 rather than replacing bytes with another
            // character; then parse a single complete JSON object.
            try { _ = new UTF8Encoding(false, true).GetCharCount(stage.Bytes); }
            catch (DecoderFallbackException) { throw new ValidationException("Cloud result is not valid UTF-8."); }
            using var document = JsonDocument.Parse(stage.Bytes, new JsonDocumentOptions { MaxDepth = 32 });
            ValidateUniqueJsonFields(document.RootElement);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(["operation", "state", "catalog", "history"]))
                throw new ValidationException("Cloud result is not a complete outcome object.");
            var outcome = document.RootElement.Deserialize<CloudReaderOutcome>(ResultJson) ??
                throw new ValidationException("Cloud result is missing.");
            if (outcome.Operation != item.Operation || outcome.State != "available")
                throw new ValidationException("Chunked result must match the exact available operation.");
            var first = CompleteLocked(item, outcome);
            return new(total, total, true, first);
        }
    }

    private static void ValidateUniqueJsonFields(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in element.EnumerateObject())
            {
                if (!names.Add(field.Name)) throw new ValidationException("Cloud result has duplicate JSON fields.");
                ValidateUniqueJsonFields(field.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) ValidateUniqueJsonFields(item);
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
            (!catalog.RequiresFullRescan || op.Kind == "catalog_recent" && op.FullCatalogRescanVersion == 1) &&
            catalog.Conversations.All(m => m?.Identity is { } id &&
                id.Provider == Provider && id.AccountScope == AccountScope &&
                (m.TitleSourceUpdatedAt is null || op.TitleEvidenceVersion == 1) && m.TitleComparisonUpdatedAt is null &&
                (m.TitleVerifiedForListUpdatedAt is null || op.TitleMatchVersion == 1 && m.Title is not null &&
                    m.TitleSourceUpdatedAt is { } revision && revision >= m.SourceUpdatedAt &&
                    m.TitleVerifiedForListUpdatedAt == m.SourceUpdatedAt)))
            return result with { Catalog = catalog with { Conversations = catalog.Conversations.ToArray() } };
        if (op.Kind == "history" && result.History is { Entries: { Length: <= 100 } } history &&
            result.Catalog is null && history.Identity == op.Identity && history.RequestedCursor == op.Cursor &&
            ValidCursor(history.NextOlderCursor) && (!history.MayHaveGaps || op.HistoryGapVersion == 1) &&
            history.Entries.All(e => e is not null) &&
            history.Entries.Select(e => e.SourceMessageId).Distinct(StringComparer.Ordinal).Count() == history.Entries.Length)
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
            prior.Catalog.NextCursor == catalog.NextCursor && prior.Catalog.RequiresFullRescan == catalog.RequiresFullRescan &&
            prior.Catalog.Conversations.SequenceEqual(catalog.Conversations)) &&
        (prior.History is null ? next.History is null : next.History is { } history &&
            prior.History.Identity == history.Identity && prior.History.RequestedCursor == history.RequestedCursor &&
            prior.History.NextOlderCursor == history.NextOlderCursor && prior.History.MayHaveGaps == history.MayHaveGaps &&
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
