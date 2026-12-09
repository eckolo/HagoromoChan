using System.Globalization;
using HagoromoChan.Contracts;
using Microsoft.Data.Sqlite;

namespace HagoromoChan.Relay;

public sealed partial class ChatStore : IDisposable
{
    private const int MaximumPageSize = 100;
    private const string DeliveryFailureMessage = "メッセージの配信に失敗しました。再試行を待っています。";
    private readonly object gate = new();
    private readonly SqliteConnection connection;
    private bool disposed;

    public string ChannelId { get; }
    public bool BodyRetrievalEnabled { get; }

    public ChatStore(string databasePath, string channelId = "hagoromo-mini", bool bodyRetrievalEnabled = false,
        bool attachmentDeliveryEnabled = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        ChannelId = channelId;
        BodyRetrievalEnabled = bodyRetrievalEnabled;
        AttachmentDeliveryEnabled = attachmentDeliveryEnabled;

        if (databasePath != ":memory:")
        {
            databasePath = Path.GetFullPath(databasePath);
            attachmentFolder = databasePath + ".attachments";
            Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        }

        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());

        try
        {
            connection.Open();
            using var pragmas = connection.CreateCommand();
            pragmas.CommandText = "PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL;";
            pragmas.ExecuteNonQuery();
            InitializeSchema();
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public ChatMessage AddUserMessage(SendMessageRequest request) =>
        request.AttachmentPreparation is null ? SaveUserMessage(request, [])
            : throw new ValidationException("添付は専用の確定操作が必要です。本文だけでは送信しません。");

    private ChatMessage SaveUserMessage(SendMessageRequest request, PreparedAttachment[] attachments, bool requireAttachmentPeer = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestId = ValidateRequestId(request.RequestId);
        var threadIntent = NormalizeThreadDestination(request.Thread);

        lock (gate)
        {
            ThrowIfDisposed();
            using var transaction = connection.BeginTransaction();
            var existing = FindMessage(requestId, transaction);
            if (existing is not null)
            {
                if (existing.Role != "user" || existing.Text != request.Text || existing.InReplyTo != request.InReplyTo ||
                    ReadThreadIntent(requestId, transaction) != threadIntent ||
                    !ReadAttachmentList(requestId, transaction).SequenceEqual(attachments.Select(item => item.Descriptor)))
                    throw new ConflictException("同じ送信IDに異なる内容が指定されています。");
                transaction.Commit();
                return existing;
            }

            var savedSubscription = ReadSavedSubscription(transaction);
            if (requireAttachmentPeer && !CanDeliverAttachments(savedSubscription, DateTimeOffset.UtcNow))
                throw new ValidationException("添付を受け取れる購読が有効ではありません。下書きを残してください。");
            if (BodyRetrievalEnabled && ConversationTextLimits.ExceedsLegacyLimit(request.Text))
            {
                if (savedSubscription is not { Active: true } ||
                    savedSubscription.Subscription.RefreshBefore <= DateTimeOffset.UtcNow ||
                    savedSubscription.Subscription.BodyRetrievalProtocol != ConversationTextLimits.BodyRetrievalVersion)
                    throw new ValidationException("長文を受け取れる購読が有効ではありません。下書きを残してください。");
                if (!ConversationTextLimits.FitsExtendedRequest(request))
                    throw new ValidationException("送信内容のJSONが1 MiBを超えています。原文を残して量を調整してください。");
            }
            else if (attachments.Length == 0 || request.Text != "")
            {
                ValidateText(request.Text);
            }

            if (request.InReplyTo is not null)
            {
                var parent = FindMessage(request.InReplyTo, transaction);
                if (parent?.Role != "assistant")
                    throw new ValidationException("返信先には、受信済みの回答を指定してください。");
            }

            var createdAt = DateTimeOffset.UtcNow;
            var message = InsertMessage(requestId, "user", request.Text, request.InReplyTo,
                requestId, createdAt, transaction);
            message = AssignThread(message, threadIntent, transaction);
            SaveAttachmentList(requestId, attachments, transaction);

            // Keep the destination after expiration or unsubscribe, so queued messages
            // cannot silently move to a different dot when a connection is replaced.
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO outbox(event_id, request_id, subscription_id, next_attempt, created_at)
                VALUES ($eventId, $requestId, $subscriptionId, $createdAt, $createdAt);
                """;
            command.Parameters.AddWithValue("$eventId", "evt_" + requestId);
            command.Parameters.AddWithValue("$requestId", requestId);
            command.Parameters.AddWithValue("$subscriptionId", (object?)savedSubscription?.Subscription.Id ?? DBNull.Value);
            command.Parameters.AddWithValue("$createdAt", Timestamp(createdAt));
            command.ExecuteNonQuery();
            if (ConversationTextLimits.ExceedsLegacyLimit(request.Text))
            {
                command.CommandText = "INSERT INTO extended_message_body(request_id) VALUES ($requestId);";
                command.ExecuteNonQuery();
            }
            transaction.Commit();
            return message;
        }
    }

    public ChatMessage AddReply(string requestId, string text, string? threadTitle = null) =>
        SaveReply(requestId, text, threadTitle);

    internal ChatMessage AddReceivedReply(string requestId, IncomingConversationText text,
        Guid[]? ids = null, PreparedAttachment[]? attachments = null) =>
        SaveReply(requestId, text.Body, text.Title, text, ids, attachments);

    private ChatMessage SaveReply(string requestId, string text, string? threadTitle,
        IncomingConversationText? incoming = null, Guid[]? ids = null, PreparedAttachment[]? attachments = null)
    {
        requestId = ValidateRequestId(requestId);
        var wireIntent = incoming is null ? null : NormalizeThreadDestination(incoming.Destination);
        if (threadTitle is not null &&
            (threadTitle.Length > 256 || string.IsNullOrWhiteSpace(threadTitle) ||
             threadTitle.Any(IsTitleControl) || new StringInfo(threadTitle).LengthInTextElements > 40))
            throw new ValidationException("スレッド名は制御文字を含まない、1行40文字以内で指定してください。");

        lock (gate)
        {
            ThrowIfDisposed();
            using var transaction = connection.BeginTransaction();
            var request = FindMessage(requestId, transaction);
            if (request?.Role != "user")
                throw new KeyNotFoundException("指定された送信メッセージが見つかりません。");

            var replyId = "reply_" + requestId;
            var existing = FindMessage(replyId, transaction);
            if (existing is not null)
            {
                if (existing.Text != text || ReadReplyTitle(replyId, transaction) != threadTitle ||
                    (incoming is not null && !MatchesReceivedIntent(replyId, wireIntent!, incoming.IsEnvelope, transaction)) ||
                    !IncomingAttachmentRetryMatches(replyId, ids, attachments, transaction))
                    throw new ConflictException("このメッセージには既に別の回答が届いています。");
                transaction.Commit();
                return existing;
            }

            if (text != "" || ids is not { Length: > 0 })
                ValidateText(text);
            if (threadTitle is not null && incoming is null && request.Thread is null)
                throw new ValidationException("無所属の発言への回答では題名を設定できません。");

            var reply = InsertMessage(replyId, "assistant", text, requestId, requestId,
                DateTimeOffset.UtcNow, transaction);
            reply = AssignThread(reply, incoming is null ? request.Thread?.ThreadId : wireIntent,
                transaction, receivedFromMcp: incoming is not null);
            SaveIncomingAttachmentList(replyId, ids, attachments, transaction);
            if (threadTitle is not null)
            {
                using var rename = connection.CreateCommand();
                rename.Transaction = transaction;
                rename.CommandText = """
                    INSERT INTO message_reply_titles(reply_id, title) VALUES ($reply, $title);
                    UPDATE message_threads SET title = $title WHERE id = $thread;
                    """;
                rename.Parameters.AddWithValue("$reply", reply.Id);
                rename.Parameters.AddWithValue("$title", threadTitle);
                rename.Parameters.AddWithValue("$thread", reply.Thread!.ThreadId);
                rename.ExecuteNonQuery();
                reply = reply with { ThreadTitle = threadTitle };
            }
            transaction.Commit();
            return reply;
        }
    }

    private static bool IsTitleControl(char c) => char.IsControl(c) || c is '\u2028' or '\u2029';

    private string? ReadReplyTitle(string replyId, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT title FROM message_reply_titles WHERE reply_id = $reply;";
        command.Parameters.AddWithValue("$reply", replyId);
        return (string?)command.ExecuteScalar();
    }

    // A proactive assistant message has no corresponding user request. Its
    // internal correlation key is its own namespaced ID, never a user GUID.
    // Keep the existing reply/outbox invariants intact.
    public ChatMessage AddProactiveMessage(string messageId, string text, ThreadDestination? thread = null) =>
        SaveProactiveMessage(messageId, text, thread);

    internal ChatMessage AddReceivedProactiveMessage(string messageId, IncomingConversationText text,
        Guid[]? ids = null, PreparedAttachment[]? attachments = null)
    {
        if (text.Title is not null)
            throw new ValidationException("スレッド名の更新は回答で指定してください。");
        return SaveProactiveMessage(messageId, text.Body, text.Destination, text, ids, attachments);
    }

    private ChatMessage SaveProactiveMessage(string messageId, string text, ThreadDestination? thread,
        IncomingConversationText? incoming = null, Guid[]? ids = null, PreparedAttachment[]? attachments = null)
    {
        if (!Guid.TryParseExact(messageId, "D", out var parsed) || parsed == Guid.Empty)
            throw new ValidationException("発言IDには有効なGUIDを指定してください。");
        if (text != "" || ids is not { Length: > 0 })
            ValidateText(text);
        var id = "proactive_" + parsed.ToString("D");
        var threadIntent = NormalizeThreadDestination(thread);

        lock (gate)
        {
            ThrowIfDisposed();
            using var transaction = connection.BeginTransaction();
            var existing = FindMessage(id, transaction);
            if (existing is not null)
            {
                if (existing.Role != "assistant" || existing.InReplyTo is not null ||
                    existing.Text != text || (incoming is null ? ReadThreadIntent(id, transaction) != threadIntent
                        : !MatchesReceivedIntent(id, threadIntent!, incoming.IsEnvelope, transaction)) ||
                    !IncomingAttachmentRetryMatches(id, ids, attachments, transaction))
                    throw new ConflictException("同じ発言IDに異なる内容が指定されています。");
                transaction.Commit();
                return existing;
            }

            // Do not insert an outbox entry or synthesize a user request.
            var message = InsertMessage(id, "assistant", text, null, id,
                DateTimeOffset.UtcNow, transaction);
            message = AssignThread(message, threadIntent, transaction, receivedFromMcp: incoming is not null);
            SaveIncomingAttachmentList(id, ids, attachments, transaction);
            transaction.Commit();
            return message;
        }
    }

    public ThreadMoveReceipt MoveMessageToThread(string operationId, string messageId, string threadId)
    {
        operationId = ValidateRequestId(operationId);
        var destination = NormalizeThreadDestination(new ThreadDestination(false, threadId))!;
        if (string.IsNullOrWhiteSpace(messageId) || messageId.Length > 80 || messageId.Any(char.IsControl))
            throw new ValidationException("正確な発言IDを一つ指定してください。");

        lock (gate)
        {
            ThrowIfDisposed();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$operation", operationId);
            command.Parameters.AddWithValue("$message", messageId);
            command.Parameters.AddWithValue("$thread", destination);
            command.CommandText = """
                SELECT change_sequence, message_id, destination, destination_position
                FROM message_thread_moves WHERE operation_id = $operation;
                """;
            ThreadMoveReceipt? previous = null;
            using (var row = command.ExecuteReader())
            {
                if (row.Read())
                {
                    if (row.GetString(1) != messageId || row.GetString(2) != destination)
                        throw new ConflictException("同じ操作IDに異なる対象または宛先が指定されています。");
                    previous = new ThreadMoveReceipt(row.GetInt64(0), messageId,
                        new ThreadMembership(destination, row.GetInt64(3)));
                }
            }
            if (previous is not null)
            {
                transaction.Commit();
                return previous;
            }

            var message = FindMessage(messageId, transaction)
                ?? throw new KeyNotFoundException("指定した発言が見つかりません。");
            if (message.Role == "user" && FindMessage("reply_" + messageId, transaction) is null)
                throw new ValidationException("回答待ちの発言は移動できません。");
            if (message.Thread?.ThreadId == destination)
                throw new ValidationException("発言はすでに指定のスレッドにあります。");

            var position = NextThreadPosition(destination, transaction);
            command.Parameters.AddWithValue("$position", position);
            command.Parameters.AddWithValue("$priorThread", (object?)message.Thread?.ThreadId ?? DBNull.Value);
            command.Parameters.AddWithValue("$priorPosition", (object?)message.Thread?.Position ?? DBNull.Value);
            command.CommandText = """
                INSERT INTO message_thread_members(message_id, thread_id, thread_position)
                VALUES ($message, $thread, $position)
                ON CONFLICT(message_id) DO UPDATE SET thread_id = excluded.thread_id,
                    thread_position = excluded.thread_position;
                INSERT INTO message_thread_moves(operation_id, message_id, destination, destination_position,
                    prior_thread, prior_position)
                VALUES ($operation, $message, $thread, $position, $priorThread, $priorPosition)
                RETURNING change_sequence;
                """;
            var change = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            transaction.Commit();
            return new ThreadMoveReceipt(change, messageId, new ThreadMembership(destination, position));
        }
    }

    public ThreadChangePage ReadThreadChanges(long after = 0, int limit = 100)
    {
        if (after < 0) throw new ValidationException("変更カーソルが無効です。");
        ValidateLimit(limit);
        lock (gate)
        {
            ThrowIfDisposed();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT event.change_sequence, event.message_id, m.thread_id, m.thread_position, m.thread_title,
                    m.original_thread, m.original_position
                FROM message_thread_moves event JOIN messages_with_threads m ON m.id = event.message_id
                WHERE event.change_sequence > $after ORDER BY event.change_sequence LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$after", after);
            command.Parameters.AddWithValue("$limit", limit + 1);
            using var row = command.ExecuteReader();
            var changes = new List<ThreadChange>();
            while (changes.Count < limit && row.Read())
                changes.Add(new ThreadChange(row.GetInt64(0), row.GetString(1),
                    new ThreadMembership(row.GetString(2), row.GetInt64(3)), row.GetString(4),
                    new OriginalThreadMembership(row.IsDBNull(5) ? null : new ThreadMembership(row.GetString(5), row.GetInt64(6)))));
            return new ThreadChangePage(changes, changes.Count == 0 ? after : changes[^1].ChangeSequence, row.Read());
        }
    }

    public MessagePage ReadMessages(long after = 0, int limit = 100)
    {
        if (after < 0)
            throw new ValidationException("メッセージ位置には0以上の値を指定してください。");
        ValidateLimit(limit);

        lock (gate)
        {
            ThrowIfDisposed();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT sequence, id, role, text, in_reply_to, created_at, thread_id, thread_position, thread_title, first_move, original_thread, original_position
                FROM messages_with_threads WHERE sequence > $after ORDER BY sequence LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$after", after);
            command.Parameters.AddWithValue("$limit", limit + 1);
            using var reader = command.ExecuteReader();
            var messages = new List<ChatMessage>();
            while (reader.Read())
                messages.Add(ReadMessage(reader));

            var hasMore = messages.Count > limit;
            if (hasMore)
                messages.RemoveAt(messages.Count - 1);
            reader.Close();
            if (AttachmentDeliveryEnabled && messages.Count > 0)
            {
                using var tx = connection.BeginTransaction();
                for (int i = 0; i < messages.Count; i++)
                {
                    var files = ReadAttachmentList(messages[i].Id, tx);
                    if (files.Length > 0)
                        messages[i] = messages[i] with { Attachments = files.Select(file =>
                            new MessageAttachment(Guid.Parse(file.Id), file.Name, file.Length, file.Sha256)).ToArray() };
                }
                tx.Commit();
            }
            var nextCursor = messages.Count == 0 ? after : messages[^1].Sequence;
            return new MessagePage(messages, nextCursor, hasMore);
        }
    }

    public ChatMessage GetRequest(string requestId)
    {
        requestId = ValidateRequestId(requestId);
        lock (gate)
        {
            ThrowIfDisposed();
            var message = FindMessage(requestId);
            if (message?.Role != "user")
                throw new KeyNotFoundException("指定された送信メッセージが見つかりません。");
            return message;
        }
    }

    public IReadOnlyList<ChatMessage> GetContext(string requestId, int limit = 12, bool withinThread = false)
    {
        ValidateLimit(limit);
        lock (gate)
        {
            var request = GetRequest(requestId);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT sequence, id, role, text, in_reply_to, created_at, thread_id, thread_position, thread_title, first_move, original_thread, original_position
                FROM messages_with_threads WHERE sequence <= $sequence
                    AND ($thread IS NULL OR thread_id = $thread)
                ORDER BY sequence DESC LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$sequence", request.Sequence);
            command.Parameters.AddWithValue("$thread", (object?)(withinThread ? request.Thread?.ThreadId : null) ?? DBNull.Value);
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            var messages = new List<ChatMessage>();
            while (reader.Read())
                messages.Add(ReadMessage(reader));
            messages.Reverse();
            return messages;
        }
    }

    public RelayStatus GetStatus()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            var subscription = ReadSavedSubscription();
            var subscribed = subscription is { Active: true } &&
                subscription.Subscription.RefreshBefore > DateTimeOffset.UtcNow;
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                    COALESCE(SUM(CASE WHEN o.delivered = 0 THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN o.delivered = 1 THEN 1 ELSE 0 END), 0)
                FROM outbox o
                WHERE NOT EXISTS (SELECT 1 FROM messages m
                    WHERE m.request_id = o.request_id AND m.role = 'assistant');
                """;
            int queued;
            int awaitingReply;
            using (var reader = command.ExecuteReader())
            {
                reader.Read();
                queued = reader.GetInt32(0);
                awaitingReply = reader.GetInt32(1);
            }

            command.CommandText = """
                SELECT last_error FROM outbox o
                WHERE delivered = 0 AND last_error IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM messages m
                    WHERE m.request_id = o.request_id AND m.role = 'assistant')
                ORDER BY created_at DESC LIMIT 1;
                """;
            var lastError = command.ExecuteScalar() as string;
            return new RelayStatus(ChannelId, subscribed, subscription?.Subscription.RefreshBefore,
                queued, awaitingReply, lastError)
            {
                BodyRetrievalProtocol = BodyRetrievalEnabled && subscribed ? subscription?.Subscription.BodyRetrievalProtocol : null,
                AttachmentReceiveProtocol = CanDeliverAttachments(subscription, DateTimeOffset.UtcNow)
                    ? AttachmentProtocolVersion : null
            };
        }
    }

    public bool CanAcceptExtendedBodies()
    {
        if (!BodyRetrievalEnabled)
            return false;
        lock (gate)
        {
            ThrowIfDisposed();
            var saved = ReadSavedSubscription();
            return saved is { Active: true } && saved.Subscription.RefreshBefore > DateTimeOffset.UtcNow &&
                saved.Subscription.BodyRetrievalProtocol == ConversationTextLimits.BodyRetrievalVersion;
        }
    }

    public Subscription? GetSubscription()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            var saved = ReadSavedSubscription();
            return saved is { Active: true } ? saved.Subscription : null;
        }
    }

    public void SaveSubscription(Subscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        if (string.IsNullOrWhiteSpace(subscription.Id))
            throw new ValidationException("購読IDが必要です。");
        if (!Uri.TryCreate(subscription.CallbackUrl, UriKind.Absolute, out var callback) ||
            callback.Scheme != Uri.UriSchemeHttps || callback.UserInfo.Length != 0 || callback.Fragment.Length != 0)
            throw new ValidationException("有効なHTTPSの通知先が必要です。");
        if (string.IsNullOrWhiteSpace(subscription.Secret))
            throw new ValidationException("通知用の署名情報が必要です。");

        lock (gate)
        {
            ThrowIfDisposed();
            using var transaction = connection.BeginTransaction();
            var saved = ReadSavedSubscription(transaction);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT COUNT(*) FROM outbox o
                WHERE subscription_id IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM messages m
                    WHERE m.request_id = o.request_id AND m.role = 'assistant');
                """;
            var outstanding = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (outstanding > 0 && saved is not null &&
                (saved.Subscription.Id != subscription.Id || saved.Subscription.CallbackUrl != subscription.CallbackUrl))
                throw new ConflictException("未回答のメッセージがあります。元の接続で回答を受信してから接続先を変更してください。");

            command.CommandText = """
                INSERT INTO subscription(singleton, id, callback_url, secret, refresh_before, active)
                VALUES (1, $id, $callback, $secret, $refreshBefore, 1)
                ON CONFLICT(singleton) DO UPDATE SET
                    id = excluded.id, callback_url = excluded.callback_url, secret = excluded.secret,
                    refresh_before = excluded.refresh_before, active = 1;
                """;
            command.Parameters.AddWithValue("$id", subscription.Id);
            command.Parameters.AddWithValue("$callback", subscription.CallbackUrl);
            command.Parameters.AddWithValue("$secret", subscription.Secret);
            command.Parameters.AddWithValue("$refreshBefore", Timestamp(subscription.RefreshBefore));
            command.ExecuteNonQuery();

            // Keep compatibility with older builds by storing optional metadata separately.
            command.CommandText = "DELETE FROM subscription_body_protocol;";
            command.ExecuteNonQuery();
            if (BodyRetrievalEnabled && subscription.BodyRetrievalProtocol == ConversationTextLimits.BodyRetrievalVersion)
            {
                command.CommandText = """
                    INSERT INTO subscription_body_protocol(singleton, subscription_id, refresh_before, protocol)
                    VALUES (1, $id, $refreshBefore, $protocol);
                    """;
                command.Parameters.AddWithValue("$protocol", ConversationTextLimits.BodyRetrievalVersion);
                command.ExecuteNonQuery();
            }

            command.CommandText = "DELETE FROM subscription_attachment_protocol;";
            command.ExecuteNonQuery();
            if (AttachmentDeliveryEnabled && subscription.AttachmentReceiveProtocol == AttachmentProtocolVersion)
            {
                command.CommandText = """
                    INSERT INTO subscription_attachment_protocol(singleton, subscription_id, refresh_before, protocol)
                    VALUES (1, $id, $refreshBefore, 1);
                    """;
                command.ExecuteNonQuery();
            }

            if (saved is not null && saved.Subscription.Id == subscription.Id &&
                saved.Subscription.CallbackUrl == subscription.CallbackUrl)
            {
                // A response from a request signed before renewal cannot invalidate
                // the verified connection or delay delivery with the renewed key.
                command.CommandText = """
                    UPDATE outbox SET generation = generation + 1
                    WHERE subscription_id = $id AND delivered = 0
                      AND NOT EXISTS (SELECT 1 FROM messages m
                        WHERE m.request_id = outbox.request_id AND m.role = 'assistant');
                    """;
                command.ExecuteNonQuery();
            }

            command.CommandText = """
                UPDATE outbox SET subscription_id = $id WHERE subscription_id IS NULL;
                UPDATE outbox SET attempts = 0, next_attempt = $now, last_error = NULL, failure_code = NULL
                WHERE subscription_id = $id AND delivered = 0 AND failure_code = 'callback_expired'
                  AND NOT EXISTS (SELECT 1 FROM messages m
                    WHERE m.request_id = outbox.request_id AND m.role = 'assistant');
                """;
            command.Parameters.AddWithValue("$now", Timestamp(DateTimeOffset.UtcNow));
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    public void Unsubscribe(string subscriptionId)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE subscription SET active = 0 WHERE id = $id;";
            command.Parameters.AddWithValue("$id", subscriptionId);
            command.ExecuteNonQuery();
        }
    }

    public PendingDelivery? GetNextDelivery(DateTimeOffset now)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            var saved = ReadSavedSubscription();
            if (saved is not { Active: true } || saved.Subscription.RefreshBefore <= now)
                return null;

            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT o.event_id, o.attempts, o.generation, m.sequence, m.id, m.role, m.text, m.in_reply_to, m.created_at, m.thread_id, m.thread_position, m.thread_title, m.first_move, m.original_thread, m.original_position
                FROM outbox o JOIN messages_with_threads m ON m.id = o.request_id
                WHERE o.delivered = 0 AND o.subscription_id = $subscriptionId AND o.next_attempt <= $now
                  AND ($bodyProtocol = 1 OR NOT EXISTS
                    (SELECT 1 FROM extended_message_body body WHERE body.request_id = o.request_id))
                  AND ($attachmentProtocol = 1 OR NOT EXISTS
                    (SELECT 1 FROM message_attachments file WHERE file.message_id = o.request_id))
                  AND NOT EXISTS (SELECT 1 FROM messages reply
                    WHERE reply.request_id = o.request_id AND reply.role = 'assistant')
                ORDER BY m.sequence LIMIT 1;
                """;
            var bodyProtocol = BodyRetrievalEnabled &&
                saved.Subscription.BodyRetrievalProtocol == ConversationTextLimits.BodyRetrievalVersion;
            var attachmentProtocol = CanDeliverAttachments(saved, now);
            command.Parameters.AddWithValue("$attachmentProtocol", attachmentProtocol ? 1 : 0);
            command.Parameters.AddWithValue("$bodyProtocol", bodyProtocol ? 1 : 0);
            command.Parameters.AddWithValue("$subscriptionId", saved.Subscription.Id);
            command.Parameters.AddWithValue("$now", Timestamp(now));
            string eventId;
            int attempts;
            int generation;
            ChatMessage message;
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read())
                    return null;
                eventId = reader.GetString(0);
                attempts = reader.GetInt32(1);
                generation = reader.GetInt32(2);
                message = ReadMessage(reader, 3);
            }

            string[] attachmentIds = [];
            if (attachmentProtocol)
            {
                using var tx = connection.BeginTransaction();
                attachmentIds = ReadAttachmentList(message.Id, tx).Select(item => item.Id).ToArray();
                tx.Commit();
            }
            return new PendingDelivery(eventId, message, saved.Subscription, attempts,
                GetContext(message.Id, withinThread: true), generation, bodyProtocol)
            {
                AttachmentIds = attachmentIds
            };
        }
    }

    public void MarkDelivered(string eventId)
    {
        lock (gate)
        {
            ThrowIfDisposed();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE outbox SET delivered = 1, last_error = NULL, failure_code = NULL WHERE event_id = $eventId;";
            command.Parameters.AddWithValue("$eventId", eventId);
            if (command.ExecuteNonQuery() == 0)
                throw new KeyNotFoundException("配信待ちのメッセージが見つかりません。");
        }
    }

    public void MarkDeliveryFailed(string eventId, string error, DateTimeOffset nextAttempt,
        int? expectedGeneration = null)
    {
        var failureCode = error switch
        {
            "callback_expired" => "callback_expired",
            "payload_too_large" => "payload_too_large",
            _ => "delivery_failed"
        };
        var failureMessage = failureCode switch
        {
            "callback_expired" => "通知の接続期限が切れました。ChatGPT側で接続を更新してください。",
            "payload_too_large" => "送信内容が通知の上限を超えたため、このメッセージの配信を停止しました。",
            _ when nextAttempt == DateTimeOffset.MaxValue => "メッセージの配信を停止しました。接続を確認して再試行してください。",
            _ => DeliveryFailureMessage
        };
        lock (gate)
        {
            ThrowIfDisposed();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE outbox SET attempts = attempts + 1, next_attempt = $nextAttempt,
                    last_error = $error, failure_code = $failureCode
                WHERE event_id = $eventId AND delivered = 0
                  AND ($expectedGeneration IS NULL OR generation = $expectedGeneration)
                  AND NOT EXISTS (SELECT 1 FROM messages m
                    WHERE m.request_id = outbox.request_id AND m.role = 'assistant');
                """;
            command.Parameters.AddWithValue("$eventId", eventId);
            command.Parameters.AddWithValue("$expectedGeneration", (object?)expectedGeneration ?? DBNull.Value);
            command.Parameters.AddWithValue("$nextAttempt", Timestamp(nextAttempt));
            command.Parameters.AddWithValue("$failureCode", failureCode);
            // Network errors may contain callback URLs or credentials. Persist only a fixed status.
            command.Parameters.AddWithValue("$error", failureMessage);
            command.ExecuteNonQuery();
        }
    }

    public int RetryFailedDeliveries()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            var saved = ReadSavedSubscription();
            var now = DateTimeOffset.UtcNow;
            if (saved is not { Active: true } || saved.Subscription.RefreshBefore <= now)
                return 0;

            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE outbox SET attempts = 0, next_attempt = $now, last_error = NULL, failure_code = NULL,
                    generation = generation + 1
                WHERE subscription_id = $subscriptionId AND delivered = 0 AND failure_code = 'delivery_failed'
                  AND NOT EXISTS (SELECT 1 FROM messages m
                    WHERE m.request_id = outbox.request_id AND m.role = 'assistant');
                """;
            command.Parameters.AddWithValue("$subscriptionId", saved.Subscription.Id);
            command.Parameters.AddWithValue("$now", Timestamp(now));
            return command.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            connection.Dispose();
        }
    }

    private void InitializeSchema()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version > 5)
            throw new InvalidOperationException("このデータベースには新しいバージョンのアプリが必要です。");

        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS metadata (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                channel_id TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS messages (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                id TEXT NOT NULL UNIQUE,
                role TEXT NOT NULL CHECK (role IN ('user', 'assistant')),
                text TEXT NOT NULL,
                in_reply_to TEXT REFERENCES messages(id),
                request_id TEXT NOT NULL,
                created_at TEXT NOT NULL,
                UNIQUE (request_id, role)
            );
            CREATE TABLE IF NOT EXISTS message_threads (
                id TEXT PRIMARY KEY NOT NULL,
                root_message_id TEXT NOT NULL UNIQUE REFERENCES messages(id),
                title TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS message_thread_members (
                message_id TEXT PRIMARY KEY NOT NULL REFERENCES messages(id),
                thread_id TEXT NOT NULL REFERENCES message_threads(id),
                thread_position INTEGER NOT NULL CHECK (thread_position > 0),
                UNIQUE (thread_id, thread_position)
            );
            CREATE TABLE IF NOT EXISTS message_thread_intents (
                message_id TEXT PRIMARY KEY NOT NULL REFERENCES messages(id),
                destination TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS message_reply_titles (
                reply_id TEXT PRIMARY KEY NOT NULL REFERENCES messages(id),
                title TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS message_thread_positions (
                thread_id TEXT PRIMARY KEY NOT NULL REFERENCES message_threads(id),
                last_position INTEGER NOT NULL CHECK (last_position > 0)
            );
            CREATE TABLE IF NOT EXISTS message_thread_moves (
                change_sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                operation_id TEXT NOT NULL UNIQUE,
                message_id TEXT NOT NULL REFERENCES messages(id),
                destination TEXT NOT NULL REFERENCES message_threads(id),
                destination_position INTEGER NOT NULL,
                prior_thread TEXT REFERENCES message_threads(id),
                prior_position INTEGER
            );
            CREATE INDEX IF NOT EXISTS thread_moves_by_message ON message_thread_moves(message_id, change_sequence);
            CREATE TABLE IF NOT EXISTS outbox (
                event_id TEXT PRIMARY KEY,
                request_id TEXT NOT NULL UNIQUE REFERENCES messages(id),
                subscription_id TEXT,
                delivered INTEGER NOT NULL DEFAULT 0 CHECK (delivered IN (0, 1)),
                attempts INTEGER NOT NULL DEFAULT 0,
                generation INTEGER NOT NULL DEFAULT 0,
                next_attempt TEXT NOT NULL,
                created_at TEXT NOT NULL,
                last_error TEXT,
                failure_code TEXT
            );
            CREATE TABLE IF NOT EXISTS subscription (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                id TEXT NOT NULL,
                callback_url TEXT NOT NULL,
                secret TEXT NOT NULL,
                refresh_before TEXT NOT NULL,
                active INTEGER NOT NULL CHECK (active IN (0, 1))
            );
            CREATE TABLE IF NOT EXISTS subscription_body_protocol (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                subscription_id TEXT NOT NULL,
                refresh_before TEXT NOT NULL,
                protocol INTEGER NOT NULL CHECK (protocol = 1)
            );
            CREATE TABLE IF NOT EXISTS subscription_attachment_protocol (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                subscription_id TEXT NOT NULL,
                refresh_before TEXT NOT NULL,
                protocol INTEGER NOT NULL CHECK (protocol = 1)
            );
            CREATE TABLE IF NOT EXISTS message_attachments (
                id TEXT PRIMARY KEY NOT NULL,
                message_id TEXT NOT NULL REFERENCES messages(id),
                position INTEGER NOT NULL CHECK(position >= 0),
                display_name TEXT NOT NULL,
                byte_length INTEGER NOT NULL CHECK(byte_length >= 0),
                sha256 TEXT NOT NULL,
                UNIQUE(message_id, position)
            );
            CREATE TABLE IF NOT EXISTS extended_message_body (
                request_id TEXT PRIMARY KEY REFERENCES messages(id)
            );
            CREATE INDEX IF NOT EXISTS outbox_pending ON outbox(delivered, next_attempt);
            INSERT INTO metadata(singleton, channel_id) VALUES (1, $channelId)
                ON CONFLICT(singleton) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$channelId", ChannelId);
        command.ExecuteNonQuery();
        command.CommandText = "SELECT channel_id FROM metadata WHERE singleton = 1;";
        if ((string?)command.ExecuteScalar() != ChannelId)
            throw new ConflictException("このデータベースは別のチャンネルに割り当てられています。");

        // Existing v1 databases keep their messages, delivery state and identities.
        // The column check also makes an interrupted or previously upgraded open safe.
        command.CommandText = "PRAGMA table_info(outbox);";
        var hasGeneration = false;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                hasGeneration |= reader.GetString(1) == "generation";
        }
        if (!hasGeneration)
        {
            command.CommandText = "ALTER TABLE outbox ADD COLUMN generation INTEGER NOT NULL DEFAULT 0;";
            command.ExecuteNonQuery();
        }
        if (version < 5)
        {
            command.CommandText = """
                INSERT OR IGNORE INTO message_thread_positions(thread_id, last_position)
                    SELECT thread_id, MAX(thread_position) FROM message_thread_members GROUP BY thread_id;
                DROP VIEW IF EXISTS messages_with_threads;
                CREATE VIEW messages_with_threads AS
                    SELECT m.*, t.thread_id, t.thread_position, h.title AS thread_title,
                        f.change_sequence AS first_move, f.prior_thread AS original_thread,
                        f.prior_position AS original_position FROM messages m
                    LEFT JOIN message_thread_members t ON t.message_id = m.id
                    LEFT JOIN message_threads h ON h.id = t.thread_id
                    LEFT JOIN message_thread_moves f ON f.change_sequence = (
                        SELECT change_sequence FROM message_thread_moves
                        WHERE message_id = m.id ORDER BY change_sequence LIMIT 1);
                PRAGMA user_version = 5;
                """;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private ChatMessage InsertMessage(string id, string role, string text, string? inReplyTo,
        string requestId, DateTimeOffset createdAt, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO messages(id, role, text, in_reply_to, request_id, created_at)
            VALUES ($id, $role, $text, $inReplyTo, $requestId, $createdAt)
            RETURNING sequence;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$role", role);
        command.Parameters.AddWithValue("$text", text);
        command.Parameters.AddWithValue("$inReplyTo", (object?)inReplyTo ?? DBNull.Value);
        command.Parameters.AddWithValue("$requestId", requestId);
        command.Parameters.AddWithValue("$createdAt", Timestamp(createdAt));
        var sequence = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        return new ChatMessage(sequence, id, role, text, inReplyTo, createdAt);
    }

    private ChatMessage? FindMessage(string id, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT sequence, id, role, text, in_reply_to, created_at, thread_id, thread_position, thread_title, first_move, original_thread, original_position FROM messages_with_threads WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadMessage(reader) : null;
    }

    private SavedSubscription? ReadSavedSubscription(SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT s.id, s.callback_url, s.secret, s.refresh_before, s.active, b.protocol, f.protocol
            FROM subscription s LEFT JOIN subscription_body_protocol b ON b.singleton = s.singleton
                AND b.subscription_id = s.id AND b.refresh_before = s.refresh_before
            LEFT JOIN subscription_attachment_protocol f ON f.singleton = s.singleton
                AND f.subscription_id = s.id AND f.refresh_before = s.refresh_before
            WHERE s.singleton = 1;
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return new SavedSubscription(new Subscription(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            ParseTimestamp(reader.GetString(3)))
        {
            BodyRetrievalProtocol = reader.IsDBNull(5) ? null : reader.GetInt32(5),
            AttachmentReceiveProtocol = reader.IsDBNull(6) ? null : reader.GetInt32(6)
        }, reader.GetBoolean(4));
    }

    private static ChatMessage ReadMessage(SqliteDataReader reader, int offset = 0) =>
        new(reader.GetInt64(offset), reader.GetString(offset + 1), reader.GetString(offset + 2),
            reader.GetString(offset + 3), reader.IsDBNull(offset + 4) ? null : reader.GetString(offset + 4),
            ParseTimestamp(reader.GetString(offset + 5)))
        {
            Thread = reader.IsDBNull(offset + 6)
                ? null : new ThreadMembership(reader.GetString(offset + 6), reader.GetInt64(offset + 7)),
            ThreadTitle = reader.IsDBNull(offset + 8) ? null : reader.GetString(offset + 8),
            OriginalThread = reader.IsDBNull(offset + 9) ? null : new OriginalThreadMembership(
                reader.IsDBNull(offset + 10) ? null : new ThreadMembership(
                    reader.GetString(offset + 10), reader.GetInt64(offset + 11)))
        };

    private const string NewThreadIntent = "new";

    private static string? NormalizeThreadDestination(ThreadDestination? destination)
    {
        if (destination is null) return null;
        if (destination.StartNew && destination.ThreadId is null) return NewThreadIntent;
        if (!destination.StartNew && Guid.TryParseExact(destination.ThreadId, "D", out var id) && id != Guid.Empty)
            return id.ToString("D");
        throw new ValidationException("新しいスレッドか、有効な宛先IDを一つ指定してください。");
    }

    private string? ReadThreadIntent(string messageId, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT destination FROM message_thread_intents WHERE message_id = $message;";
        command.Parameters.AddWithValue("$message", messageId);
        return (string?)command.ExecuteScalar();
    }

    private const string ReceivedIntentPrefix = "wire:";

    private bool MatchesReceivedIntent(string messageId, string intent, bool isEnvelope, SqliteTransaction transaction)
    {
        var recorded = ReadThreadIntent(messageId, transaction);
        if (recorded?.StartsWith(ReceivedIntentPrefix, StringComparison.Ordinal) == true)
            return recorded == ReceivedIntentPrefix + intent;
        // Already delivered legacy plain text can be retried without moving
        // it or allocating another ID after upgrading the receiver.
        return !isEnvelope;
    }

    private ChatMessage AssignThread(ChatMessage message, string? intent, SqliteTransaction transaction,
        bool receivedFromMcp = false)
    {
        if (intent is null) return message;
        var threadId = intent == NewThreadIntent ? Guid.NewGuid().ToString("D") : intent;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$message", message.Id);
        command.Parameters.AddWithValue("$thread", threadId);
        if (intent == NewThreadIntent)
        {
            var firstLine = message.Text.Trim().Split(['\r', '\n', '\u2028', '\u2029'], 2)[0];
            var line = new string(firstLine.Where(c => !IsTitleControl(c)).ToArray()).Trim();
            if (line.Length == 0) line = "新規";
            var title = new StringInfo(line);
            command.Parameters.AddWithValue("$title",
                title.LengthInTextElements <= 40 ? line : title.SubstringByTextElements(0, 40) + "…");
            command.CommandText = "INSERT INTO message_threads(id, root_message_id, title) VALUES ($thread, $message, $title);";
            command.ExecuteNonQuery();
        }
        var position = NextThreadPosition(threadId, transaction);
        command.Parameters.AddWithValue("$position", position);
        command.CommandText = """
            INSERT INTO message_thread_members(message_id, thread_id, thread_position)
            VALUES ($message, $thread, $position);
            """;
        command.ExecuteNonQuery();
        command.Parameters.AddWithValue("$intent", receivedFromMcp ? ReceivedIntentPrefix + intent : intent);
        command.CommandText = "INSERT INTO message_thread_intents(message_id, destination) VALUES ($message, $intent);";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT title FROM message_threads WHERE id = $thread;";
        return message with
        {
            Thread = new ThreadMembership(threadId, position),
            ThreadTitle = (string?)command.ExecuteScalar()
        };
    }

    private long NextThreadPosition(string threadId, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$thread", threadId);
        command.CommandText = """
            INSERT INTO message_thread_positions(thread_id, last_position)
            SELECT id, 1 FROM message_threads WHERE id = $thread
            ON CONFLICT(thread_id) DO UPDATE SET last_position = last_position + 1
            RETURNING last_position;
            """;
        return command.ExecuteScalar() is long position ? position :
            throw new ValidationException("指定されたスレッドは見つかりません。");
    }

    private static string ValidateRequestId(string requestId)
    {
        if (!Guid.TryParseExact(requestId, "D", out var parsed) || parsed == Guid.Empty)
            throw new ValidationException("送信IDには有効なGUIDを指定してください。");
        return parsed.ToString("D");
    }

    private static void ValidateText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || ConversationTextLimits.ExceedsLegacyLimit(text))
            throw new ValidationException($"本文には1文字以上{ConversationTextLimits.LegacyCodeUnitLimit} UTF-16単位以下のテキストを指定してください。");
    }

    private static void ValidateLimit(int limit)
    {
        if (limit < 1 || limit > MaximumPageSize)
            throw new ValidationException($"取得件数には1以上{MaximumPageSize}以下の値を指定してください。");
    }

    private static string Timestamp(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string timestamp) =>
        DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);

    private sealed record SavedSubscription(Subscription Subscription, bool Active);
}
