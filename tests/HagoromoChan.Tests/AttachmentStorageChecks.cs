using HagoromoChan.Contracts;
using HagoromoChan.Relay;

internal static class AttachmentStorageChecks
{
    public static void PersistenceAndBinding()
    {
        string folder = Directory.CreateTempSubdirectory("hagoromo-attachments-").FullName;
        try
        {
            string db = Path.Combine(folder, "conversations.db");
            var id = Guid.NewGuid();
            var requestId = Guid.NewGuid().ToString("D");
            var request = new SendMessageRequest(requestId, "", null);
            byte[] fixture = [0, 255, 17, 2];
            using var source = new MemoryStream(fixture);
            var attachment = PreparedAttachment.Read(id, "拡張子なし", source, fixture.Length);
            fixture[1] = 0;
            using (var store = new ChatStore(db))
            {
                var issued = store.AddUserMessageWithAttachments(request, [attachment]);
                var retry = store.AddUserMessageWithAttachments(request, [attachment]);
                Check(issued.Id == requestId && issued.Sequence == retry.Sequence);
                Throws<ConflictException>(() => store.AddUserMessage(request));
                Throws<ConflictException>(() => store.AddUserMessageWithAttachments(
                    new SendMessageRequest(Guid.NewGuid().ToString("D"), "other", null), [attachment]));
                var plain = store.AddUserMessage(new SendMessageRequest(Guid.NewGuid().ToString("D"), "通常文", null));
                Throws<KeyNotFoundException>(() => store.OpenMessageAttachment(plain.Id, id));
                Check(store.ReadMessages(0, 10).Messages.Count == 2);
            }
            using (var store = new ChatStore(db))
            {
                var item = store.OpenMessageAttachment(requestId, id);
                using var stream = item.Original;
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                Check(item.Descriptor.Name == "拡張子なし" && bytes.ToArray().SequenceEqual(new byte[] { 0, 255, 17, 2 }));
                Check(Directory.GetFiles(db + ".attachments").Length == 1);
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    public static void InvalidSnapshotsAndRollback()
    {
        var id = Guid.NewGuid();
        using var source = new MemoryStream([12, 34]);
        Throws<ValidationException>(() => PreparedAttachment.Read(id, "../escape", source, 2));
        Throws<ValidationException>(() => PreparedAttachment.Read(id, "x", source, PreparedAttachment.MaximumBytes + 1));
        Throws<ValidationException>(() => PreparedAttachment.Read(id, "x", source, 1));
        source.Position = 0;
        Throws<ValidationException>(() => PreparedAttachment.Read(id, "x", source, 3));
        source.Position = 0;
        var attachment = PreparedAttachment.Read(id, "x", source, 2);
        string folder = Directory.CreateTempSubdirectory("hagoromo-attachments-").FullName;
        try
        {
            string db = Path.Combine(folder, "conversations.db");
            string originals = Directory.CreateDirectory(db + ".attachments").FullName;
            File.WriteAllBytes(Path.Combine(originals, id.ToString("D")), [55, 55]);
            using var store = new ChatStore(db);
            var requestId = Guid.NewGuid().ToString("D");
            var request = new SendMessageRequest(requestId, "rollback", null);
            Throws<ValidationException>(() => store.AddUserMessageWithAttachments(request, [attachment, attachment]));
            Throws<ConflictException>(() => store.AddUserMessageWithAttachments(request, [attachment]));
            Check(store.ReadMessages(0, 10).Messages.Count == 0);
            Throws<KeyNotFoundException>(() => store.OpenMessageAttachment(requestId, id));
            Check(store.GetStatus().QueuedCount == 0);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    public static void ExpiryAndMemoryBudget()
    {
        var clock = new ManualTimeProvider();
        using var stage = new AttachmentPreparation(clock);
        Guid first = stage.Start().Id, second = stage.Start().Id, third = stage.Start().Id;
        byte[] sample = new byte[PreparedAttachment.MaximumBytes];
        StoredAttachment Add(Guid session, int bytes, Guid? id = null)
        {
            using var input = new MemoryStream(sample, 0, bytes);
            return stage.StageAsync(session, id ?? Guid.NewGuid(), "source", input,
                bytes, CancellationToken.None).GetAwaiter().GetResult();
        }

        var a = Add(first, sample.Length);
        Check(stage.Describe(first, Guid.Parse(a.Id)) == a);
        Throws<KeyNotFoundException>(() => stage.Describe(second, Guid.Parse(a.Id)));
        Throws<ConflictException>(() => Add(first, 0, Guid.Parse(a.Id)));
        Add(first, sample.Length);
        Throws<ValidationException>(() => Add(first, 1));
        Add(second, sample.Length);
        Add(second, sample.Length);
        Throws<ValidationException>(() => Add(third, 1));

        clock.Now += TimeSpan.FromMinutes(6);
        Throws<KeyNotFoundException>(() => stage.Describe(first, Guid.Parse(a.Id)));
        var fresh = stage.Start().Id;
        Add(fresh, sample.Length);
        using var shortSource = new MemoryStream([2, 3]);
        var retry = Guid.NewGuid();
        Throws<ValidationException>(() => stage.StageAsync(fresh, retry, "source", shortSource,
            3, CancellationToken.None).GetAwaiter().GetResult());
        Add(fresh, 2, retry);
    }

    public static void CommitAndNegotiateDelivery()
    {
        string folder = Directory.CreateTempSubdirectory("hagoromo-attachment-commit-").FullName;
        try
        {
            var clock = new ManualTimeProvider();
            using var stage = new AttachmentPreparation(clock);
            using var store = new ChatStore(Path.Combine(folder, "conversations.db"),
                bodyRetrievalEnabled: true, attachmentDeliveryEnabled: true);
            var subscribed = new Subscription("sub", "https://example.test/", "unused",
                DateTimeOffset.UtcNow.AddHours(1)) { BodyRetrievalProtocol = 1 };
            store.SaveSubscription(subscribed);
            var batch = stage.Start().Id;
            var fileId = Guid.NewGuid();
            using var data = new MemoryStream([12, 255, 0, 7]);
            var file = stage.StageAsync(batch, fileId, "raw", data, 4, CancellationToken.None)
                .GetAwaiter().GetResult();
            var request = new SendMessageRequest(Guid.NewGuid().ToString("D"), "", null);
            var submission = new PreparedMessageSubmission(request, [fileId]);

            Throws<ValidationException>(() => stage.Commit(batch, submission, store));
            Check(stage.Describe(batch, fileId) == file && store.ReadMessages().Messages.Count == 0);
            store.SaveSubscription(subscribed with { AttachmentReceiveProtocol = 1 });
            var first = stage.Commit(batch, submission, store);
            var event1 = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
            Check(event1.Message.Id == first.Id && event1.AttachmentIds.SequenceEqual([file.Id]));
            var json = System.Text.Encoding.UTF8.GetString(WebhookClient.CreateEventBody(event1));
            Check(json.Contains("\"attachment_ids\":[\"" + file.Id + "\"]", StringComparison.Ordinal));
            Check(!json.Contains("raw", StringComparison.Ordinal));
            Throws<KeyNotFoundException>(() => stage.Describe(batch, fileId));
            clock.Now += TimeSpan.FromMinutes(6);
            Check(stage.Commit(batch, submission, store).Sequence == first.Sequence);
            Throws<ConflictException>(() => stage.Commit(batch,
                submission with { Message = request with { Text = "changed" } }, store));

            store.SaveSubscription(subscribed);
            var plain = store.AddUserMessage(new SendMessageRequest(Guid.NewGuid().ToString("D"), "本文のみ", null));
            var event2 = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
            Check(event2.Message.Id == plain.Id && event2.AttachmentIds.Count == 0);
            var oldJson = System.Text.Encoding.UTF8.GetString(WebhookClient.CreateEventBody(event2));
            Check(!oldJson.Contains("attachment_", StringComparison.Ordinal));
            store.MarkDelivered(event2.EventId);
            Check(store.GetNextDelivery(DateTimeOffset.UtcNow) is null);
            store.SaveSubscription(subscribed with { AttachmentReceiveProtocol = 1 });
            Check(store.GetNextDelivery(DateTimeOffset.UtcNow)?.EventId == event1.EventId);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    public static void AuthorizedMcpRead()
    {
        string dir = Directory.CreateTempSubdirectory("hagoromo-attachment-mcp-").FullName;
        try
        {
            using var disabled = new ChatStore(":memory:");
            using var enabled = new ChatStore(Path.Combine(dir, "conversations.db"), attachmentDeliveryEnabled: true);
            using var hook = new AcceptCallback();
            var legacy = new McpHandler(disabled, hook);
            var handler = new McpHandler(enabled, hook);
            System.Text.Json.JsonElement Call(McpHandler target, string method, object parameters) =>
                System.Text.Json.JsonSerializer.SerializeToElement(target.HandleAsync(
                    System.Text.Json.JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id = 1, method, @params = parameters }),
                    CancellationToken.None).GetAwaiter().GetResult());
            bool HasReadTool(McpHandler target) => Call(target, "tools/list", new { }).GetProperty("result")
                .GetProperty("tools").EnumerateArray().Any(v => v.GetProperty("name").GetString() == "get_attachment_chunk");
            var subscribe = new
            {
                name = "message.created",
                arguments = new { channel_id = "hagoromo-mini", attachment_receive_version = 1 },
                delivery = new { mode = "webhook", url = "https://example.test/", secret =
                    "whsec_" + Convert.ToBase64String(new byte[32]) }
            };
            Check(!HasReadTool(legacy) && HasReadTool(handler));
            Check(Call(legacy, "events/subscribe", subscribe).TryGetProperty("error", out _));
            Check(Call(handler, "events/subscribe", subscribe).TryGetProperty("result", out _));
            var request = Guid.NewGuid().ToString("D");
            var plain = enabled.AddUserMessage(new(Guid.NewGuid().ToString("D"), "other", null));
            var bytes = Enumerable.Range(0, 35001).Select(x => (byte)(x * 31)).ToArray();
            var id = Guid.NewGuid();
            using var source = new MemoryStream(bytes);
            var item = PreparedAttachment.Read(id, "日本語", source, bytes.Length);
            enabled.AddUserMessageWithAttachments(new(request, "", null), [item], requireAttachmentPeer: true);

            System.Text.Json.JsonElement Read(string requestId, int offset, Guid? fileId = null) =>
                Call(handler, "tools/call", new
                {
                    name = "get_attachment_chunk",
                    arguments = new { request_id = requestId, attachment_id = fileId ?? id, offset }
                }).GetProperty("result");
            var mismatch = Read(plain.Id, 0);
            Check(mismatch.GetProperty("isError").GetBoolean());
            Check(Read(request, bytes.Length).GetProperty("isError").GetBoolean());
            using var assembled = new MemoryStream();
            int position = 0;
            while (true)
            {
                var result = Read(request, position);
                Check(result.GetRawText() == Read(request, position).GetRawText() && result.GetRawText().Length < 24 * 1024);
                using var page = System.Text.Json.JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
                var info = page.RootElement;
                Check(info.GetProperty("request_id").GetString() == request);
                Check(info.GetProperty("attachment_id").GetString() == item.Descriptor.Id);
                Check(info.GetProperty("sha256").GetString() == item.Descriptor.Sha256);
                var coded = info.GetProperty("data_base64url").GetString()!.Replace('-', '+').Replace('_', '/');
                var incoming = Convert.FromBase64String(coded.PadRight((coded.Length + 3) / 4 * 4, '='));
                Check(incoming.Length <= ChatStore.AttachmentPageBytes && info.GetProperty("offset").GetInt32() == position);
                assembled.Write(incoming);
                var next = info.GetProperty("next_offset");
                if (next.ValueKind == System.Text.Json.JsonValueKind.Null) break;
                Check(next.GetInt32() == position + incoming.Length);
                position = next.GetInt32();
            }
            Check(assembled.ToArray().SequenceEqual(bytes));
            enabled.Unsubscribe(enabled.GetSubscription()!.Id);
            Check(Read(request, 0).GetProperty("isError").GetBoolean());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    public static void MappedIncomingAttachments()
    {
        string dir = Directory.CreateTempSubdirectory("hagoromo-attachment-incoming-").FullName;
        try
        {
            using var store = new ChatStore(Path.Combine(dir, "conversations.db"), attachmentDeliveryEnabled: true);
            using var preparation = new AttachmentPreparation();
            using var webhooks = new AcceptCallback();
            var handler = new McpHandler(store, webhooks, null, preparation);
            var request = store.AddUserMessage(new SendMessageRequest(Guid.NewGuid().ToString("D"), "依頼", null)
                { Thread = new ThreadDestination(true, null) });
            var threadId = request.Thread!.ThreadId;
            string Envelope(string title) => "HAGOROMO-MESSAGE\n" +
                System.Text.Json.JsonSerializer.Serialize(new { version = 1, text = "", thread_id = threadId, thread_title = title });
            string standalone = Guid.NewGuid().ToString("D");
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            var binary = Enumerable.Range(0, 15000).Select(x => (byte)(x * 23)).ToArray();
            string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(binary));

            System.Text.Json.JsonElement Call(string name, object arguments) =>
                System.Text.Json.JsonSerializer.SerializeToElement(handler.HandleAsync(
                    System.Text.Json.JsonSerializer.SerializeToElement(new
                    {
                        jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments }
                    }), CancellationToken.None).GetAwaiter().GetResult());
            bool Error(System.Text.Json.JsonElement response) =>
                response.TryGetProperty("error", out _) ||
                (response.GetProperty("result").TryGetProperty("isError", out var flag) && flag.GetBoolean());
            System.Text.Json.JsonElement Put(string kind, string target, Guid id, int offset, int length,
                string? hash = null)
            {
                var encoded = Convert.ToBase64String(binary, offset, length).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                return Call("stage_attachment_chunk", new
                {
                    destination_type = kind, destination_id = target, attachment_id = id,
                    file_name = "拡張子なし", total_bytes = binary.Length, sha256 = hash ?? digest, offset,
                    data_base64url = encoded
                });
            }

            var replyArgs = new { request_id = request.Id, text = Envelope("回答の題名"), attachment_ids = new[] { first } };
            var sendArgs = new { channel_id = "hagoromo-mini", message_id = standalone, text = Envelope("能動発言の題名"),
                attachment_ids = new[] { second } };

            Check(Error(Put("reply", request.Id, first, 9000, 6000)));
            var part = Put("reply", request.Id, first, 0, 9000);
            Check(!Error(part) && part.GetRawText() == Put("reply", request.Id, first, 0, 9000).GetRawText());
            var missingReply = Call("reply", replyArgs);
            var missingSend = Call("send_message", sendArgs);
            foreach (var failure in new[] { missingReply, missingSend })
            {
                Check(Error(failure) && failure.GetProperty("result").GetProperty("structuredContent")
                    .GetProperty("reason").GetString() == "attachment_not_prepared");
            }
            Check(store.GetRequest(request.Id).ThreadTitle == "依頼" && store.ReadMessages().Messages.Count == 1);
            Check(Error(Put("send_message", standalone, first, 9000, 6000)));
            Check(!Error(Put("reply", request.Id, first, 9000, 6000)));
            var reply = Call("reply", replyArgs);
            Check(!Error(reply) && reply.GetRawText() == Call("reply", replyArgs).GetRawText());
            Check(store.GetRequest(request.Id).ThreadTitle == "回答の題名");
            Check(Error(Call("reply", new { request_id = request.Id, text = "changed" })));
            Check(!Error(Put("send_message", standalone, second, 0, 9000)));
            Check(!Error(Put("send_message", standalone, second, 9000, 6000)));
            var sent = Call("send_message", sendArgs);
            Check(!Error(sent) && sent.GetRawText() == Call("send_message", sendArgs).GetRawText());
            Check(store.GetRequest(request.Id).ThreadTitle == "能動発言の題名");
            Check(!Error(Call("reply", replyArgs)) && store.GetRequest(request.Id).ThreadTitle == "能動発言の題名");
            Check(store.ReadMessages().Messages.Count == 3);
            foreach (var (target, id) in new[] { ("reply_" + request.Id, first), ("proactive_" + standalone, second) })
            {
                var (metadata, original) = store.OpenMessageAttachment(target, id);
                using (original)
                using (var recovered = new MemoryStream())
                {
                    original.CopyTo(recovered);
                    Check(metadata.Sha256 == digest && recovered.ToArray().SequenceEqual(binary));
                }
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    public static void AttachmentPendingReplay()
    {
        var dir = Directory.CreateTempSubdirectory("hagoromo-attachment-pending-");
        try
        {
            var pending = new HagoromoChan.Desktop.PendingMessageStore(dir.FullName);
            var receipt = new AttachmentDraftReceipt(Guid.NewGuid(),
                [new(Guid.NewGuid(), "未知形式", 2, new string('a', 64))]);
            var request = new SendMessageRequest(Guid.NewGuid().ToString("D"), "", null)
            {
                Thread = new(false, Guid.NewGuid().ToString("D")),
                AttachmentPreparation = receipt
            };
            pending.SaveAsync(request, CancellationToken.None).GetAwaiter().GetResult();
            var loaded = pending.LoadAsync(CancellationToken.None).GetAwaiter().GetResult()!;
            Check(loaded.RequestId == request.RequestId && loaded.Thread == request.Thread &&
                loaded.Text.Length == 0 && loaded.AttachmentPreparation?.SessionId == receipt.SessionId &&
                loaded.AttachmentPreparation.Files.SequenceEqual(receipt.Files));
            using var legacy = new ChatStore(":memory:");
            Throws<ValidationException>(() => legacy.AddUserMessage(loaded with { Text = "本文だけ送らない" }));
            Check(legacy.ReadMessages().Messages.Count == 0);
        }
        finally { dir.Delete(recursive: true); }
    }

    private sealed class AcceptCallback : WebhookClient
    {
        public override Task VerifyAsync(Subscription subscription, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private static void Check(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Attachment invariant did not hold.");
    }
}
