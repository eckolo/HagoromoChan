using HagoromoChan.Contracts;
using Microsoft.AspNetCore.Http.Features;

namespace HagoromoChan.Relay;

internal sealed partial class AttachmentPreparation : IDisposable
{
    private const int MaxSessions = 8, MaxFiles = 5;
    private const long MaxSessionBytes = 20L * 1024 * 1024, MaxBytes = 40L * 1024 * 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly object gate = new();
    private readonly Dictionary<Guid, Session> sessions = new();
    private readonly TimeProvider clock;
    private readonly ITimer sweep;
    private long reserved;
    private bool disposed;

    private sealed class Session(DateTimeOffset expires)
    {
        public DateTimeOffset Expires { get; } = expires;
        public Dictionary<Guid, Slot> Files { get; } = new();
        public long Reserved { get; set; }
    }

    private sealed class Slot(int size)
    {
        public int Size { get; } = size;
        public PreparedAttachment? Attachment { get; set; }
    }

    public AttachmentPreparation() : this(TimeProvider.System) { }

    internal AttachmentPreparation(TimeProvider clock)
    {
        this.clock = clock;
        sweep = clock.CreateTimer(_ =>
        {
            lock (gate)
                if (!disposed)
                    Prune();
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    internal (Guid Id, DateTimeOffset Expires) Start()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Prune();
            if (sessions.Count >= MaxSessions)
                throw new ValidationException("添付を準備できる件数を超えました。");
            var id = Guid.NewGuid();
            var expires = clock.GetUtcNow() + Lifetime;
            sessions.Add(id, new Session(expires));
            return (id, expires);
        }
    }

    internal async Task<StoredAttachment> StageAsync(Guid sessionId, Guid attachmentId, string name,
        Stream source, int length, CancellationToken cancellationToken)
    {
        if (length is < 0 or > PreparedAttachment.MaximumBytes)
            throw new ValidationException("添付ファイルの送信上限を超えています。");
        Session session;
        Slot slot;
        lock (gate)
        {
            session = FindActive(sessionId);
            if (session.Files.ContainsKey(attachmentId))
                throw new ConflictException("同じ添付IDの準備がすでに開始されています。");
            if (session.Files.Count >= MaxFiles || session.Reserved + length > MaxSessionBytes || reserved + length > MaxBytes)
                throw new ValidationException("添付の件数または一時保持容量を超えました。");
            slot = new Slot(length);
            session.Files.Add(attachmentId, slot);
            session.Reserved += length;
            reserved += length;
        }

        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30), clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
            PreparedAttachment item;
            try
            {
                item = await PreparedAttachment.ReadAsync(attachmentId, name, source, length, linked.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new ValidationException("添付の取り込みが時間内に終わりませんでした。");
            }

            lock (gate)
            {
                if (disposed || session.Expires <= clock.GetUtcNow())
                    throw new ValidationException("添付の準備期限が切れました。");
                slot.Attachment = item;
                return item.Descriptor;
            }
        }
        catch
        {
            lock (gate)
                if (!disposed && session.Files.Remove(attachmentId))
                {
                    session.Reserved -= slot.Size;
                    reserved -= slot.Size;
                    Prune();
                }
            throw;
        }
    }

    internal StoredAttachment Describe(Guid sessionId, Guid attachmentId)
    {
        lock (gate)
        {
            var session = FindActive(sessionId);
            if (!session.Files.TryGetValue(attachmentId, out var slot) || slot.Attachment is null)
                throw new KeyNotFoundException("準備済みの添付がありません。");
            return slot.Attachment.Descriptor;
        }
    }

    internal ChatMessage Commit(Guid sessionId, PreparedMessageSubmission submission, ChatStore store)
    {
        ArgumentNullException.ThrowIfNull(submission);
        var ids = submission.AttachmentIds?.ToArray() ?? [];
        if (ids.Length is < 1 or > MaxFiles || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new ValidationException("添付IDの件数または内容が無効です。");

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // Look up an already committed message before touching the ephemeral
            // batch, so the same request can be retried after expiry or restart.
            if (store.ReplayAttachedUserMessage(submission.Message, ids) is { } delivered)
                return delivered;
            Session session;
            try { session = FindActive(sessionId); }
            catch (KeyNotFoundException) { throw new AttachmentPreparationExpiredException(); }
            var batch = ids.Select(id => session.Files.TryGetValue(id, out var slot) && slot.Attachment is not null
                ? slot.Attachment
                : throw new KeyNotFoundException("準備済みの添付がありません。")).ToArray();
            var saved = store.AddUserMessageWithAttachments(submission.Message, batch, requireAttachmentPeer: true);
            foreach (var id in ids)
            {
                var slot = session.Files[id];
                session.Files.Remove(id);
                session.Reserved -= slot.Size;
                reserved -= slot.Size;
            }
            return saved;
        }
    }

    private Session FindActive(Guid id)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Prune();
        if (!sessions.TryGetValue(id, out var session) || session.Expires <= clock.GetUtcNow())
            throw new KeyNotFoundException("添付の準備期限が切れました。");
        return session;
    }

    private void Prune()
    {
        var now = clock.GetUtcNow();
        PruneIncoming(now);
        foreach (var item in sessions.Where(pair => pair.Value.Expires <= now &&
                 pair.Value.Files.Values.All(slot => slot.Attachment is not null)).ToArray())
        {
            reserved -= item.Value.Reserved;
            sessions.Remove(item.Key);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            sessions.Clear();
            incomingFiles.Clear();
            reserved = 0;
        }
        sweep.Dispose();
    }
}

internal sealed class AttachmentPreparationExpiredException : Exception;

internal sealed record PreparedMessageSubmission(SendMessageRequest Message, Guid[]? AttachmentIds);

internal static class AttachmentPreparationRoutes
{
    internal const string Root = "/api/attachments/preparation";

    // Called only after the loopback and token checks. Existing message limits
    // and the MCP ingress remain unchanged.
    internal static void ApplyBodyLimit(HttpContext context, ChatStore store)
    {
        if (HttpMethods.IsPut(context.Request.Method) && context.Request.Path.StartsWithSegments(Root) &&
            context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = PreparedAttachment.MaximumBytes;
        else if (HttpMethods.IsPost(context.Request.Method) &&
            context.Request.Path.StartsWithSegments(Root) && context.Request.Path.Value?.EndsWith("/commit", StringComparison.Ordinal) == true &&
            store.CanAcceptExtendedBodies() &&
            context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } commitLimit)
            commitLimit.MaxRequestBodySize = ConversationTextLimits.ExtendedHttpRequestBytes;
    }

    internal static void MapRoutes(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Root, (AttachmentPreparation store) =>
        {
            var session = store.Start();
            return Results.Ok(new { id = session.Id, expires = session.Expires });
        });
        endpoints.MapPost(Root + "/{sessionId:guid}/commit", (Guid sessionId,
            PreparedMessageSubmission submission, AttachmentPreparation preparation, ChatStore store) =>
        {
            try
            {
                var saved = preparation.Commit(sessionId, submission, store);
                var result = store.ReadMessages(saved.Sequence - 1, 1).Messages.Single();
                return Results.Ok(result);
            }
            catch (AttachmentPreparationExpiredException)
            {
                return Results.Json(new ApiError("添付の準備期限が切れました。"), statusCode: StatusCodes.Status410Gone);
            }
        });
        var fileRoute = Root + "/{sessionId:guid}/{attachmentId:guid}";
        endpoints.MapPut(fileRoute, async (Guid sessionId, Guid attachmentId, HttpRequest request,
            AttachmentPreparation store, CancellationToken cancellationToken) =>
        {
            if (request.ContentLength is not long length || length < 0 || length > PreparedAttachment.MaximumBytes)
                return Results.BadRequest(new ApiError("添付のサイズが無効です。"));
            if (!string.Equals(request.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            var name = request.Headers["X-Attachment-Name"].ToString();
            if (name.Length > 3072)
                return Results.BadRequest(new ApiError("添付の表示名が長すぎます。"));
            var descriptor = await store.StageAsync(sessionId, attachmentId, Uri.UnescapeDataString(name),
                request.Body, (int)length, cancellationToken);
            return Results.Ok(descriptor);
        });
        endpoints.MapGet(fileRoute, (Guid sessionId, Guid attachmentId, AttachmentPreparation store) =>
            Results.Ok(store.Describe(sessionId, attachmentId)));
    }
}
