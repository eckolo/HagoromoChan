using System.Net;
using System.Text;
using System.Text.Json;
using HagoromoChan.Contracts;
using HagoromoChan.Relay;
using HagoromoChan.Testing;

public static class ProtocolChecks
{
    private const string TestSecret = "whsec_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
    private const string CallbackUrl = "https://callback.example.test/events/hagoromo";

    public static void RunAll()
    {
        SignatureMatchesIndependentVector();
        PrivateAddressesAndInvalidUrlsAreRejected();
        ProductionVerifierRejectsLoopbackAsync().GetAwaiter().GetResult();
        FailedVerificationLeavesStoreUnboundAsync().GetAwaiter().GetResult();
        TwoConversationRoundsAndUnsubscribeAsync().GetAwaiter().GetResult();
        AllAdvertisedToolClassificationsAsync().GetAwaiter().GetResult();
        AllAdvertisedEventClassificationsAsync().GetAwaiter().GetResult();
        InvalidProtocolRequestsHaveExpectedErrorsAsync().GetAwaiter().GetResult();
        ThreadRoutingAsync().GetAwaiter().GetResult();
        AssistantMessageParityAsync().GetAwaiter().GetResult();
        ThreadMovementAcrossDeliveryAsync().GetAwaiter().GetResult();
    }

    private static async Task AllAdvertisedToolClassificationsAsync()
    {
        // The schema itself determines the plugin UI's Read/Write category.
        // Cover every capability combination, including optional attachment
        // read and staging, rather than sampling only the default tools.
        foreach (var body in new[] { false, true })
        foreach (var attachments in new[] { false, true })
        foreach (var attachmentStage in new[] { false, true })
        {
            using var store = new ChatStore(":memory:", bodyRetrievalEnabled: body,
                attachmentDeliveryEnabled: attachments);
            using var webhooks = new TestWebhookClient();
            using var preparation = attachmentStage ? new AttachmentPreparation() : null;
            var handler = new McpHandler(store, webhooks, null, preparation);
            var read = new HashSet<string> { "get_context", "get_pending_work_retrieval", "get_pending_cloud_read", "get_pending_cloud_send" };
            var write = new HashSet<string> { "reply", "send_message", "move_message_to_thread", "import_cloud_answer",
                "complete_work_retrieval", "complete_work_discovery", "complete_work_answer_choices", "complete_cloud_read", "stage_cloud_read_chunk", "complete_cloud_send_boundary", "claim_cloud_send",
                "finish_cloud_send", "complete_cloud_send_observation", "record_cloud_dot_origin", "stop_unclaimed_cloud_send" };
            if (body) read.Add("get_message_chunk");
            if (attachments) read.Add("get_attachment_chunk");
            if (attachments && attachmentStage) write.Add("stage_attachment_chunk");

            var tools = Result(await CallAsync(handler, "tools/list")).GetProperty("tools")
                .EnumerateArray().ToDictionary(tool => tool.GetProperty("name").GetString()!);
            True(tools.Keys.ToHashSet().SetEquals(read.Concat(write)),
                "All tool names must match the intended operation and capability set.");
            foreach (var (name, tool) in tools)
            {
                var annotations = tool.GetProperty("annotations");
                Equal(read.Contains(name), annotations.GetProperty("readOnlyHint").GetBoolean());
                // Moving an existing message changes its original membership;
                // keep that explicit rather than presenting it as additive.
                Equal(name == "move_message_to_thread", annotations.GetProperty("destructiveHint").GetBoolean());
                True(annotations.GetProperty("idempotentHint").GetBoolean(),
                    "Exact retry has no extra effect: " + name);
                True(!annotations.GetProperty("openWorldHint").GetBoolean(),
                    "The relay operation is local: " + name);
                True(!string.IsNullOrWhiteSpace(tool.GetProperty("description").GetString()),
                    "Tool description must state the operation: " + name);
            }
        }
    }

    private static async Task AllAdvertisedEventClassificationsAsync()
    {
        using var store = new ChatStore(":memory:", bodyRetrievalEnabled: true, attachmentDeliveryEnabled: true);
        using var webhooks = new TestWebhookClient();
        using var preparation = new AttachmentPreparation();
        var handler = new McpHandler(store, webhooks, null, preparation);
        var specs = Result(await CallAsync(handler, "events/list")).GetProperty("events")
            .EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!);
        var expected = new (string Name, string Channel, string[] Payload)[]
        {
            ("message.created", "hagoromo-mini", ["request_id", "channel_id", "text", "in_reply_to", "context"]),
            ("work.retrieval.requested", "hagoromo-work-retrieval", ["channel_id", "operation_id"]),
            ("cloud.read.requested", "hagoromo-cloud-reader", ["channel_id", "session_id", "operation_id"]),
            ("cloud.send.requested", "hagoromo-cloud-sender", ["channel_id", "session_id", "operation_id", "request_id"])
        };
        True(specs.Keys.ToHashSet().SetEquals(expected.Select(e => e.Name)),
            "Every wire event retains its distinct public event identity.");
        var tools = Result(await CallAsync(handler, "tools/list")).GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()!).ToHashSet();
        True(!tools.Overlaps(specs.Keys), "Subscription events are not Read/Write callable tools.");
        foreach (var (name, channel, payload) in expected)
        {
            var spec = specs[name];
            True(spec.GetProperty("delivery").EnumerateArray().Single().GetString() == "webhook",
                "Each event uses authenticated webhook delivery.");
            string? Channel(JsonElement schema) => schema.GetProperty("properties").GetProperty("channel_id")
                .GetProperty("enum").EnumerateArray().Single().GetString();
            Equal(channel, Channel(spec.GetProperty("inputSchema")));
            Equal(channel, Channel(spec.GetProperty("payloadSchema")));
            True(spec.GetProperty("payloadSchema").GetProperty("required").EnumerateArray()
                .Select(e => e.GetString()!).ToHashSet().SetEquals(payload),
                "Event payload must match its distinct consumer contract: " + name);
            True(!spec.TryGetProperty("annotations", out _), "Read/Write annotations belong to tools, not Events.");
            // No cross-event filter can subscribe by accident.
            foreach (var wrong in expected.Where(e => e.Channel != channel))
            {
                var mismatch = await CallAsync(handler, "events/subscribe", new
                {
                    name, arguments = new { channel_id = wrong.Channel },
                    delivery = new { mode = "webhook", url = CallbackUrl, secret = TestSecret }
                });
                True(mismatch.TryGetProperty("error", out _), "Reject mismatched event/channel before registering.");
            }
        }
        True(store.GetSubscription() is null && store.GetWorkWakeRegistration() is null,
            "Invalid subscriptions cannot alter existing routing.");
    }

    private static async Task AssistantMessageParityAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "hagoromo-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "conversations.db");
        try
        {
            using var webhooks = new TestWebhookClient();
            string threadId, rootId, requestId, noticeId;
            long noticeSequence;
            static string Body(string body, string? threadId, string? title) =>
                "HAGOROMO-MESSAGE\n" + JsonSerializer.Serialize(new { version = 1, text = body,
                    thread_id = threadId, thread_title = title });
            static object Call(bool reply, string channel, string id, string text) => reply
                ? new { name = "reply", arguments = new { request_id = id, text } }
                : new { name = "send_message", arguments = new { channel_id = channel, message_id = id, text } };
            async Task AssertReason(McpHandler handler, bool reply, string channel, string id, string text, string reason)
            {
                var error = Result(await CallAsync(handler, "tools/call", Call(reply, channel, id, text)));
                True(error.GetProperty("isError").GetBoolean(), "Invalid assistant message must be rejected.");
                Equal(reason, error.GetProperty("structuredContent").GetProperty("reason").GetString());
            }

            using (var store = new ChatStore(database))
            {
                var handler = new McpHandler(store, webhooks);
                var root = store.AddUserMessage(NewMessage("original") with { Thread = new ThreadDestination(true, null) });
                rootId = root.Id;
                threadId = root.Thread!.ThreadId;
                var request = store.AddUserMessage(NewMessage("reply here") with
                    { Thread = new ThreadDestination(false, threadId) });
                requestId = request.Id;
                var context = ToolPayload(await CallAsync(handler, "tools/call",
                    new { name = "get_context", arguments = new { request_id = requestId } }));
                True(context.GetProperty("assistant_message_title_supported").GetBoolean(), "Read-only title capability missing.");

                var missingThread = Guid.NewGuid().ToString("D");
                foreach (var reply in new[] { false, true })
                {
                    var id = reply ? requestId : Guid.NewGuid().ToString("D");
                    await AssertReason(handler, reply, store.ChannelId, id, "HAGOROMO-MESSAGE\n{}", "invalid_text_format");
                    await AssertReason(handler, reply, store.ChannelId, id, Body("", threadId, "not saved"), "invalid_body");
                    await AssertReason(handler, reply, store.ChannelId, id, Body("text", "not-an-id", "ignored"), "invalid_thread_id");
                    await AssertReason(handler, reply, store.ChannelId, id, Body("text", missingThread, "ignored"), "thread_not_found");
                    await AssertReason(handler, reply, store.ChannelId, id, Body("text", threadId, "a\nb"), "invalid_thread_title");
                    await AssertReason(handler, reply, store.ChannelId, id, Body("text", threadId, new string('a', 41)), "invalid_thread_title");
                    Equal(2, store.ReadMessages().Messages.Count);
                    Equal("original", store.GetRequest(rootId).ThreadTitle);
                    True(!store.ReadMessages().Messages.Any(m => m.InReplyTo == requestId), "Rejected calls cannot complete a request.");
                }

                noticeId = Guid.NewGuid().ToString("D");
                var notice = ToolPayload(await CallAsync(handler, "tools/call",
                    Call(false, store.ChannelId, noticeId, Body("notice", threadId, "new title"))));
                noticeSequence = notice.GetProperty("sequence").GetInt64();
                Equal("new title", store.GetRequest(rootId).ThreadTitle);
                True(store.ReadMessages().Messages.Last().InReplyTo is null, "Standalone message cannot complete a request.");
                var final = ToolPayload(await CallAsync(handler, "tools/call",
                    Call(true, store.ChannelId, requestId, Body("answer", threadId, "latest title"))));
                Equal("latest title", store.GetRequest(rootId).ThreadTitle);
                Equal(requestId, store.ReadMessages().Messages.Last().InReplyTo);
                Equal(4L, final.GetProperty("thread").GetProperty("position").GetInt64());

                foreach (var reply in new[] { false, true })
                {
                    var id = reply ? rootId : Guid.NewGuid().ToString("D");
                    var named = ToolPayload(await CallAsync(handler, "tools/call",
                        Call(reply, store.ChannelId, id, Body("new content", null, "initial title"))));
                    var thread = named.GetProperty("thread");
                    Equal("initial title", thread.GetProperty("title").GetString());
                    Equal(1L, thread.GetProperty("position").GetInt64());
                    True(thread.GetProperty("thread_id").GetString() != threadId, "No thread may be inferred from a request.");
                }
            }

            using var reopened = new ChatStore(database);
            var reader = new McpHandler(reopened, webhooks);
            var replay = ToolPayload(await CallAsync(reader, "tools/call",
                Call(false, reopened.ChannelId, noticeId, Body("notice", threadId, "new title"))));
            Equal(noticeSequence, replay.GetProperty("sequence").GetInt64());
            Equal("latest title", reopened.GetRequest(rootId).ThreadTitle);
            await AssertReason(reader, false, reopened.ChannelId, noticeId,
                Body("notice", threadId, "conflicting title"), "message_conflict");
            Equal("latest title", reopened.GetRequest(rootId).ThreadTitle);
            Equal(6, reopened.ReadMessages().Messages.Count);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task ThreadMovementAcrossDeliveryAsync()
    {
        // Independent expected cases: each state at movement × both explicit
        // destinations and no destination. Race has the same invariants for either serialization.
        string[] states = ["queued", "delivered", "answered", "racing"];
        string[] routes = ["prior", "current", "unspecified"];
        var expected = new HashSet<string>
        {
            "queued/prior", "queued/current", "queued/unspecified",
            "delivered/prior", "delivered/current", "delivered/unspecified",
            "answered/prior", "answered/current", "answered/unspecified",
            "racing/prior", "racing/current", "racing/unspecified"
        };
        var actual = new HashSet<string>();
        var failures = new List<string>();
        foreach (var state in states)
        foreach (var route in routes)
        {
            True(actual.Add(state + "/" + route), "Duplicate scenario.");
            var directory = Directory.CreateTempSubdirectory("hagoromo-movement-").FullName;
            var database = Path.Combine(directory, "conversations.db");
            try
            {
                using var webhooks = new TestWebhookClient();
                string a, b, requestId, moveId = Guid.NewGuid().ToString("D");
                string replyText;
                ChatMessage original;
                ThreadMoveReceipt moved;
                var fileId = Guid.NewGuid();
                var bytes = new byte[] { 1, 2, 255, 0 };
                SendMessageRequest request;
                object moveArgs, replyArgs, standaloneArgs;
                using (var store = new ChatStore(database, attachmentDeliveryEnabled: true))
                {
                    store.SaveSubscription(new Subscription("movement-sub", CallbackUrl, TestSecret,
                        DateTimeOffset.UtcNow.AddHours(1)) { AttachmentReceiveProtocol = 1 });
                    var handler = new McpHandler(store, webhooks);
                    var source = store.AddUserMessage(NewMessage("source") with { Thread = new(true, null) });
                    a = source.Thread!.ThreadId;
                    var parent = store.AddReply(source.Id, "quoted");
                    var target = store.AddUserMessage(NewMessage("target") with { Thread = new(true, null) });
                    b = target.Thread!.ThreadId;
                    store.AddReply(target.Id, "target answer");
                    // A request can be the only member of its original thread while
                    // quoting an assistant from a different thread. Its now-empty old ID
                    // remains a valid explicit destination, not an instruction to remap.
                    request = NewMessage("pending text", parent.Id) with
                    {
                        Thread = route == "prior" && state == "queued" ? new(true, null) : new(false, a)
                    };
                    requestId = request.RequestId;
                    using var input = new MemoryStream(bytes);
                    var file = PreparedAttachment.Read(fileId, "test.bin", input, bytes.Length);
                    store.AddUserMessageWithAttachments(request, [file], requireAttachmentPeer: true);
                    original = store.ReadMessages().Messages.Single(m => m.Id == requestId);
                    a = original.Thread!.ThreadId;
                    var delivery = store.GetNextDelivery(DateTimeOffset.UtcNow)!;
                    if (state == "queued")
                    {
                        // The retry lease, attempts and failure status must not be
                        // reset by movement. Advance time only through the normal due argument.
                        store.MarkDeliveryFailed(delivery.EventId, "timeout", DateTimeOffset.UtcNow.AddMinutes(10),
                            delivery.Generation);
                        delivery = store.GetNextDelivery(DateTimeOffset.UtcNow.AddMinutes(11))!;
                        Equal(1, delivery.Attempts);
                    }
                    using var originalEvent = JsonDocument.Parse(WebhookClient.CreateEventBody(delivery));
                    Equal(requestId, delivery.Message.Id);
                    Equal("evt_" + requestId, delivery.EventId);
                    True(delivery.AttachmentIds.SequenceEqual([file.Descriptor.Id]), "Initial file binding.");
                    if (state is "delivered" or "answered")
                        store.MarkDelivered(delivery.EventId);

                    replyText = route == "unspecified" ? "final" :
                        "HAGOROMO-MESSAGE\n" + JsonSerializer.Serialize(new
                        { version = 1, text = "final", thread_id = route == "prior" ? a : b, thread_title = "answer title" });
                    replyArgs = new { name = "reply", arguments = new { request_id = requestId, text = replyText } };
                    var standaloneId = Guid.NewGuid().ToString("D");
                    standaloneArgs = new { name = "send_message", arguments = new
                        { channel_id = store.ChannelId, message_id = standaloneId, text = replyText } };
                    moveArgs = new { name = "move_message_to_thread", arguments = new
                        { channel_id = store.ChannelId, operation_id = moveId, message_id = requestId, thread_id = b } };
                    var conflictTarget = new { name = "move_message_to_thread", arguments = new
                        { channel_id = "other-channel", operation_id = moveId, message_id = requestId, thread_id = b } };
                    Equal(-32602, (await CallAsync(handler, "tools/call", conflictTarget)).GetProperty("error").GetProperty("code").GetInt32());

                    var beforeInvalidMove = store.GetStatus();
                    foreach (var invalidDestination in new[] { a, "not-a-guid", Guid.NewGuid().ToString("D") })
                    {
                        var invalidMove = new { name = "move_message_to_thread", arguments = new
                        {
                            channel_id = store.ChannelId, operation_id = moveId,
                            message_id = requestId, thread_id = invalidDestination
                        } };
                        True(Result(await CallAsync(handler, "tools/call", invalidMove)).GetProperty("isError").GetBoolean(),
                            "Same-thread, malformed and unknown destination must all fail.");
                    }
                    Equal(beforeInvalidMove, store.GetStatus());
                    Equal(original.Thread, store.GetRequest(requestId).Thread);
                    Equal(0, store.ReadThreadChanges().Changes.Count);

                    if (state == "answered")
                        ToolPayload(await CallAsync(handler, "tools/call", replyArgs));
                    var status = store.GetStatus();
                    var historyCursor = store.ReadMessages().NextCursor;
                    if (state == "racing")
                    {
                        await Task.WhenAll(
                            Task.Run(async () => ToolPayload(await CallAsync(handler, "tools/call", replyArgs))),
                            Task.Run(async () => ToolPayload(await CallAsync(handler, "tools/call", moveArgs))));
                    }
                    var receipt = ToolPayload(await CallAsync(handler, "tools/call", moveArgs));
                    var changes = store.ReadThreadChanges();
                    var change = changes.Changes.Single();
                    moved = new(change.ChangeSequence, requestId, change.Thread);
                    Equal(receipt.GetProperty("change_sequence").GetInt64(), change.ChangeSequence);
                    Equal(b, change.Thread.ThreadId);
                    Equal(new OriginalThreadMembership(original.Thread), change.OriginalThread);
                    var conflictingReplay = new { name = "move_message_to_thread", arguments = new
                    { channel_id = store.ChannelId, operation_id = moveId, message_id = requestId, thread_id = a } };
                    True(Result(await CallAsync(handler, "tools/call", conflictingReplay)).GetProperty("isError").GetBoolean(),
                        "A reused operation ID with changed destination must not undo the move.");
                    var current = store.ReadMessages().Messages.Single(m => m.Id == requestId);
                    Equal(original.Sequence, current.Sequence);
                    Equal(original.CreatedAt, current.CreatedAt);
                    Equal(original.Text, current.Text);
                    Equal(original.InReplyTo, current.InReplyTo);
                    True(current.Attachments!.SequenceEqual(original.Attachments!), "Movement preserves attachment descriptors.");
                    Equal(moved.Thread, current.Thread);
                    Equal(new OriginalThreadMembership(original.Thread), current.OriginalThread);
                    if (state != "racing")
                    {
                        Equal(0, store.ReadMessages(historyCursor).Messages.Count);
                        Equal(status, store.GetStatus());
                    }
                    // Original send retries do not undo moves, re-deliver, or add messages.
                    Equal(moved.Thread, store.AddUserMessageWithAttachments(request, [file], requireAttachmentPeer: true).Thread);
                    var context = ToolPayload(await CallAsync(handler, "tools/call",
                        new { name = "get_context", arguments = new { request_id = requestId } }));
                    var messages = context.GetProperty("messages").EnumerateArray().ToArray();
                    Equal(requestId, messages[^1].GetProperty("message_id").GetString());
                    Equal(b, messages[^1].GetProperty("thread").GetProperty("thread_id").GetString());
                    if (state == "queued")
                    {
                        True(store.GetNextDelivery(DateTimeOffset.UtcNow) is null, "Move cannot make a not-yet-due retry eligible.");
                        var waiting = store.GetNextDelivery(DateTimeOffset.UtcNow.AddMinutes(11))!;
                        Equal(delivery.EventId, waiting.EventId);
                        Equal(delivery.Generation, waiting.Generation);
                        Equal(delivery.Attempts, waiting.Attempts);
                        Equal(moved.Thread, waiting.Message.Thread);
                        True(waiting.AttachmentIds.SequenceEqual(delivery.AttachmentIds), "Move cannot change delivery attachment IDs.");
                        using var movedEvent = JsonDocument.Parse(WebhookClient.CreateEventBody(waiting));
                        var originalRoot = originalEvent.RootElement;
                        var movedRoot = movedEvent.RootElement;
                        foreach (var key in new[] { "eventId", "name", "timestamp", "cursor" })
                            Equal(originalRoot.GetProperty(key).GetRawText(), movedRoot.GetProperty(key).GetRawText());
                        var originalData = originalRoot.GetProperty("data");
                        var movedData = movedRoot.GetProperty("data");
                        foreach (var key in new[] { "request_id", "channel_id", "text", "in_reply_to",
                            "attachment_version", "attachment_ids" })
                            Equal(originalData.GetProperty(key).GetRawText(), movedData.GetProperty(key).GetRawText());
                        Equal(target.Id, movedData.GetProperty("context")[0].GetProperty("message_id").GetString());
                        True(originalData.GetProperty("context").GetRawText() != movedData.GetProperty("context").GetRawText(),
                            "Unsent event context follows current membership; stored event identity is unchanged.");
                        store.MarkDelivered(waiting.EventId);
                    }
                    True(store.GetNextDelivery(DateTimeOffset.UtcNow) is null, "Delivered or completed requests must not be replayed.");
                    // Persist a proactive utterance before final reply; this cannot complete a waiting request.
                    var beforeNotice = store.GetStatus();
                    ToolPayload(await CallAsync(handler, "tools/call", standaloneArgs));
                    Equal(beforeNotice, store.GetStatus());
                }

                using var reopened = new ChatStore(database, attachmentDeliveryEnabled: true);
                var reader = new McpHandler(reopened, webhooks);
                Equal(moved.Thread, reopened.GetRequest(requestId).Thread);
                Equal(moved.ChangeSequence, ToolPayload(await CallAsync(reader, "tools/call", moveArgs))
                    .GetProperty("change_sequence").GetInt64());
                Equal(1, reopened.ReadThreadChanges().Changes.Count);
                Equal(0, reopened.ReadThreadChanges(moved.ChangeSequence).Changes.Count);
                var reply = ToolPayload(await CallAsync(reader, "tools/call", replyArgs));
                var standalone = ToolPayload(await CallAsync(reader, "tools/call", standaloneArgs));
                var resultThread = reply.GetProperty("thread").GetProperty("thread_id").GetString();
                var noticeThread = standalone.GetProperty("thread").GetProperty("thread_id").GetString();
                if (route == "unspecified")
                {
                    True(resultThread != a && resultThread != b && noticeThread != a && noticeThread != b &&
                        resultThread != noticeThread, "Unspecified routing creates distinct fresh topics for both entrances.");
                }
                else
                {
                    Equal(route == "prior" ? a : b, resultThread);
                    Equal(resultThread, noticeThread);
                }
                var stored = reopened.ReadMessages().Messages.Single(m => m.Id == "reply_" + requestId);
                Equal(requestId, stored.InReplyTo);
                Equal("final", stored.Text);
                Equal(0, reopened.GetStatus().AwaitingReplyCount);
                Equal(0, reopened.GetStatus().QueuedCount);
                True(reopened.GetNextDelivery(DateTimeOffset.UtcNow) is null, "No queued work remains after final answer.");

                // Both assistant entrances retain receipt identity and original intent after movement.
                foreach (var message in new[] { stored, reopened.ReadMessages().Messages.Single(m =>
                    m.Id == standalone.GetProperty("stored_message_id").GetString()) })
                {
                    var destination = message.Thread!.ThreadId == b ? a : b;
                    var op = Guid.NewGuid().ToString("D");
                    var args = new { name = "move_message_to_thread", arguments = new
                        { channel_id = reopened.ChannelId, operation_id = op, message_id = message.Id, thread_id = destination } };
                    ToolPayload(await CallAsync(reader, "tools/call", args));
                    var again = ToolPayload(await CallAsync(reader, "tools/call", message.InReplyTo is null ? standaloneArgs : replyArgs));
                    Equal(message.Sequence, again.GetProperty("sequence").GetInt64());
                    Equal(destination, again.GetProperty("thread").GetProperty("thread_id").GetString());
                    Equal(message.InReplyTo, reopened.ReadMessages().Messages.Single(m => m.Id == message.Id).InReplyTo);
                }
                Equal(3, reopened.ReadThreadChanges().Changes.Count);
                Equal(7, reopened.ReadMessages().Messages.Count);
            }
            catch (Exception error)
            {
                var name = state + "/" + route;
                failures.Add(name);
                TestDiagnostic.Exception(TestDiagnosticLevel.Error, "Thread movement " + name, error);
            }
            finally { Directory.Delete(directory, true); }
        }
        True(actual.SetEquals(expected), "All independent movement scenarios must run exactly once.");
        True(failures.Count == 0, "Failed movement scenarios: " + string.Join(", ", failures));
        // Negative control: the independently fixed expected matrix cannot accept a missing case.
        True(!actual.Where(c => c != "queued/prior").ToHashSet().SetEquals(expected),
            "Missing movement scenario must be detected.");
    }

    private static async Task ThreadRoutingAsync()
    {
        using var store = new ChatStore(":memory:");
        using var webhooks = new TestWebhookClient();
        var handler = new McpHandler(store, webhooks);
        var legacy = NewMessage("unassigned");
        Equal("/api/messages", ConversationMessageRoutes.ForSend(legacy));
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        True(!JsonSerializer.SerializeToElement(legacy, wire).TryGetProperty("thread", out _),
            "A legacy message must retain its old JSON shape.");
        store.AddUserMessage(legacy);

        var root = legacy with
        {
            RequestId = Guid.NewGuid().ToString("D"),
            Text = "thread root",
            Thread = new ThreadDestination(true, null)
        };
        Equal("/api/thread-messages", ConversationMessageRoutes.ForSend(root));
        var saved = store.AddUserMessage(root);
        var threadId = saved.Thread!.ThreadId;
        var noticeId = Guid.NewGuid().ToString("D");
        const string envelopePrefix = "HAGOROMO-MESSAGE\n";
        static string Envelope(string body, string? id, string? title = null) =>
            envelopePrefix + JsonSerializer.Serialize(
                new { version = 1, text = body, thread_id = id, thread_title = title });
        var proactive = new
        {
            name = "send_message",
            arguments = new
            {
                channel_id = store.ChannelId, message_id = noticeId, text = Envelope("thread update", threadId)
            }
        };
        var delivered = ToolPayload(await CallAsync(handler, "tools/call", proactive));
        var replayed = ToolPayload(await CallAsync(handler, "tools/call", proactive));
        Equal(threadId, delivered.GetProperty("thread").GetProperty("thread_id").GetString());
        Equal(2L, delivered.GetProperty("thread").GetProperty("position").GetInt64());
        Equal(delivered.GetProperty("sequence").GetInt64(), replayed.GetProperty("sequence").GetInt64());
        Equal(3, store.ReadMessages().Messages.Count);

        var invalid = await CallAsync(handler, "tools/call", new
        {
            name = "send_message",
            arguments = new
            {
                channel_id = store.ChannelId, message_id = Guid.NewGuid().ToString("D"), text = "invalid",
                thread = new { thread_id = threadId }
            }
        });
        Equal(-32602, invalid.GetProperty("error").GetProperty("code").GetInt32());
        var changedDestination = Result(await CallAsync(handler, "tools/call", new
        {
            name = "send_message",
            arguments = new { channel_id = store.ChannelId, message_id = noticeId, text = "thread update" }
        }));
        True(changedDestination.GetProperty("isError").GetBoolean(), "A retry must keep the original destination.");
        Equal(3, store.ReadMessages().Messages.Count);

        var standalone = ToolPayload(await CallAsync(handler, "tools/call", new
        {
            name = "send_message",
            arguments = new
            {
                channel_id = store.ChannelId, message_id = Guid.NewGuid().ToString("D"), text = Envelope("new thread", "")
            }
        }));
        True(standalone.GetProperty("thread").GetProperty("thread_id").GetString() != threadId,
            "Starting a thread creates another stable ID.");
        var initialReply = store.AddReply(saved.Id, "initial answer");
        var oldReplyReplay = ToolPayload(await CallAsync(handler, "tools/call", new
        { name = "reply", arguments = new { request_id = saved.Id, text = "initial answer" } }));
        Equal(initialReply.Id, oldReplyReplay.GetProperty("reply_id").GetString());
        Equal(threadId, oldReplyReplay.GetProperty("thread").GetProperty("thread_id").GetString());
        var follow = store.AddUserMessage(NewMessage("follow-up", initialReply.Id) with
        {
            Thread = new ThreadDestination(false, threadId)
        });
        var contextResult = ToolPayload(await CallAsync(handler, "tools/call", new
        {
            name = "get_context", arguments = new { request_id = follow.Id }
        }));
        Equal(1, contextResult.GetProperty("text_envelope_version").GetInt32());
        var context = contextResult.GetProperty("messages");
        Equal(4, context.GetArrayLength());
        Equal("thread root", context[0].GetProperty("text").GetString());
        Equal("thread update", context[1].GetProperty("text").GetString());
        Equal(saved.Id, context[2].GetProperty("in_reply_to").GetString());
        Equal(initialReply.Id, context[3].GetProperty("in_reply_to").GetString());
        Equal(threadId, context[3].GetProperty("thread").GetProperty("thread_id").GetString());
        Equal("thread root", context[3].GetProperty("thread").GetProperty("title").GetString());
        var invalidTitle = Result(await CallAsync(handler, "tools/call", new
        {
            name = "reply", arguments = new { request_id = follow.Id, text = Envelope("final", threadId, "two\nlines") }
        }));
        True(invalidTitle.GetProperty("isError").GetBoolean(), "Multiline titles are rejected atomically.");
        var invalidLegacy = await CallAsync(handler, "tools/call", new
        {
            name = "reply", arguments = new { request_id = legacy.RequestId, text = "final", thread_title = "not an argument" }
        });
        Equal(-32602, invalidLegacy.GetProperty("error").GetProperty("code").GetInt32());
        Equal(6, store.ReadMessages().Messages.Count);
        var final = new { name = "reply", arguments = new { request_id = follow.Id, text = Envelope("final", threadId, "New title") } };
        var firstFinal = ToolPayload(await CallAsync(handler, "tools/call", final));
        var reply = store.ReadMessages().Messages.Last();
        Equal(follow.Id, reply.InReplyTo);
        Equal(threadId, reply.Thread!.ThreadId);
        Equal(5L, reply.Thread.Position);
        Equal("New title", reply.ThreadTitle);
        Equal("New title", store.GetRequest(root.RequestId).ThreadTitle);
        var more = store.AddUserMessage(NewMessage("more") with
        {
            Thread = new ThreadDestination(false, threadId)
        });
        store.AddReply(more.Id, "another reply", "Most recent title");
        var finalReplay = ToolPayload(await CallAsync(handler, "tools/call", final));
        Equal(firstFinal.GetProperty("reply_id").GetString(), finalReplay.GetProperty("reply_id").GetString());
        Equal("Most recent title", store.GetRequest(root.RequestId).ThreadTitle);
        var conflict = Result(await CallAsync(handler, "tools/call", new
        {
            name = "reply", arguments = new { request_id = follow.Id, text = Envelope("final", threadId, "different") }
        }));
        True(conflict.GetProperty("isError").GetBoolean(), "A different title is not an identical retry.");
        Equal(9, store.ReadMessages().Messages.Count);
        var target = standalone.GetProperty("thread").GetProperty("thread_id").GetString();
        var moveId = Guid.NewGuid().ToString("D");
        var move = new
        {
            name = "move_message_to_thread",
            arguments = new { channel_id = store.ChannelId, operation_id = moveId, message_id = reply.Id, thread_id = target }
        };
        var moved = ToolPayload(await CallAsync(handler, "tools/call", move));
        Equal(target, moved.GetProperty("thread_id").GetString());
        Equal(2L, moved.GetProperty("position").GetInt64());
        Equal(moved.GetProperty("change_sequence").GetInt64(),
            ToolPayload(await CallAsync(handler, "tools/call", move)).GetProperty("change_sequence").GetInt64());
        var rejected = await CallAsync(handler, "tools/call", new
        {
            name = "move_message_to_thread",
            arguments = new { channel_id = "other-channel", operation_id = moveId, message_id = reply.Id, thread_id = target }
        });
        Equal(-32602, rejected.GetProperty("error").GetProperty("code").GetInt32());
        Equal(follow.Id, store.ReadMessages().Messages.Single(m => m.Id == reply.Id).InReplyTo);
        Equal(9, store.ReadMessages().Messages.Count);
        Equal(1, store.ReadThreadChanges().Changes.Count);

        var plain = """{"version":1,"text":"普通のJSON例"}""";
        var plainId = Guid.NewGuid().ToString("D");
        var plainArgs = new { name = "send_message", arguments = new { channel_id = store.ChannelId, message_id = plainId, text = plain } };
        var plainResult = ToolPayload(await CallAsync(handler, "tools/call", plainArgs));
        var plainThread = plainResult.GetProperty("thread").GetProperty("thread_id").GetString();
        True(Guid.TryParseExact(plainThread, "D", out _), "An ordinary body receives a fresh thread ID.");
        Equal(plain, store.ReadMessages().Messages.Last().Text);
        Equal(plainThread, ToolPayload(await CallAsync(handler, "tools/call", plainArgs))
            .GetProperty("thread").GetProperty("thread_id").GetString());
        var newLegacyReply = new { name = "reply", arguments = new { request_id = legacy.RequestId, text = "普通の返事" } };
        var newReplyResult = ToolPayload(await CallAsync(handler, "tools/call", newLegacyReply));
        var newReplyThread = newReplyResult.GetProperty("thread").GetProperty("thread_id").GetString();
        True(Guid.TryParseExact(newReplyThread, "D", out _) && newReplyThread != plainThread,
            "A plain reply gets an independent fresh thread.");
        Equal(legacy.RequestId, store.ReadMessages().Messages.Last().InReplyTo);
        Equal(newReplyThread, ToolPayload(await CallAsync(handler, "tools/call", newLegacyReply))
            .GetProperty("thread").GetProperty("thread_id").GetString());

        var another = store.AddUserMessage(NewMessage("belongs to the original topic") with
        { Thread = new ThreadDestination(false, threadId) });
        var otherReply = new { name = "reply", arguments = new { request_id = another.Id, text = Envelope("cross topic reply", target) } };
        var otherResult = ToolPayload(await CallAsync(handler, "tools/call", otherReply));
        Equal(target, otherResult.GetProperty("thread").GetProperty("thread_id").GetString());
        Equal(another.Id, store.ReadMessages().Messages.Last().InReplyTo);
        var otherDestination = new { name = "reply", arguments = new { request_id = another.Id, text = Envelope("cross topic reply", threadId) } };
        True(Result(await CallAsync(handler, "tools/call", otherDestination)).GetProperty("isError").GetBoolean(),
            "Changing reply membership on retry must fail.");

        foreach (var malformed in new[] { envelopePrefix + "{",
            envelopePrefix + """{"version":2,"text":"future"}""", Envelope("unknown thread", Guid.NewGuid().ToString("D")) })
        {
            var bad = new { name = "send_message", arguments = new
                { channel_id = store.ChannelId, message_id = Guid.NewGuid().ToString("D"), text = malformed } };
            True(Result(await CallAsync(handler, "tools/call", bad)).GetProperty("isError").GetBoolean(),
                "A malformed envelope, unknown version, or missing destination must fail instead of displaying raw JSON.");
        }
        var legacyId = Guid.NewGuid().ToString("D");
        var savedLegacy = store.AddProactiveMessage(legacyId, "old accepted");
        var legacyReplay = ToolPayload(await CallAsync(handler, "tools/call", new
        { name = "send_message", arguments = new { channel_id = store.ChannelId, message_id = legacyId, text = "old accepted" } }));
        True(!legacyReplay.TryGetProperty("thread", out _), "An already stored legacy retry must not assign a new thread.");
        Equal(savedLegacy.Sequence, legacyReplay.GetProperty("sequence").GetInt64());
        Equal(14, store.ReadMessages().Messages.Count);
    }

    private static void SignatureMatchesIndependentVector()
    {
        // Expected bytes were computed independently with Python's hashlib/hmac implementation.
        var body = Encoding.UTF8.GetBytes("""{"eventId":"evt_0123456789abcdef","data":{"text":"こんにちは\nline"}}""");
        var signature = WebhookClient.CreateSignature(TestSecret, "evt_0123456789abcdef", 1764000000, body);
        Equal("v1,9a2odGijYALgJkYUVZS15MaYixpn3z/PVqrL2MMerJo=", signature);
        True(signature != WebhookClient.CreateSignature(TestSecret, "evt_0123456789abcdef", 1764000001, body),
            "Changing the signing timestamp must change the signature.");
        True(signature != WebhookClient.CreateSignature(TestSecret, "different-event", 1764000000, body),
            "The event identifier is covered by the signature.");
        Throws<WebhookDeliveryException>(() => WebhookClient.CreateSignature("whsec_invalid", "id", 1, body));
        Throws<WebhookDeliveryException>(() => WebhookClient.CreateSignature(
            "whsec_" + Convert.ToBase64String(new byte[8]), "id", 1, body));
    }

    private static void PrivateAddressesAndInvalidUrlsAreRejected()
    {
        string[] rejected =
        [
            "0.0.0.0", "10.1.2.3", "100.100.100.200", "127.0.0.1", "169.254.169.254",
            "172.16.0.1", "172.31.255.255", "192.168.1.1", "192.0.0.1", "192.0.2.1",
            "198.18.0.1", "198.51.100.1", "203.0.113.1", "224.0.0.1", "255.255.255.255",
            "168.63.129.16", "::", "::1", "::ffff:127.0.0.1", "::ffff:10.0.0.1",
            "fe80::1", "fc00::1", "ff02::1", "2001::1", "2001:db8::1", "2002:7f00:1::1", "3fff::1"
        ];
        foreach (var address in rejected)
            True(!WebhookClient.IsPublicAddress(IPAddress.Parse(address)), $"Non-public address {address} must be rejected.");

        string[] accepted = ["8.8.8.8", "1.1.1.1", "::ffff:8.8.8.8", "2001:4860:4860::8888", "2606:4700:4700::1111"];
        foreach (var address in accepted)
            True(WebhookClient.IsPublicAddress(IPAddress.Parse(address)), $"Public address {address} must be accepted.");

        string[] invalidUrls =
        [
            "http://example.test/callback", "ftp://example.test/callback", "/relative",
            "https://user:password@example.test/callback", "https://example.test/callback#fragment"
        ];
        foreach (var url in invalidUrls)
            Throws<WebhookDeliveryException>(() => WebhookClient.ValidateCallbackUri(url));
        Equal(CallbackUrl, WebhookClient.ValidateCallbackUri(CallbackUrl).AbsoluteUri);
    }

    private static async Task ProductionVerifierRejectsLoopbackAsync()
    {
        using var webhooks = new WebhookClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var subscription = new Subscription("sub_loopback", "https://127.0.0.1:9/callback",
            TestSecret, DateTimeOffset.UtcNow.AddHours(1));
        var exception = await ThrowsAsync<WebhookDeliveryException>(() => webhooks.VerifyAsync(subscription, timeout.Token));
        Equal("non_public_callback", exception.Reason);
        True(!exception.Retryable, "A private callback address is permanently invalid.");
    }

    private static async Task FailedVerificationLeavesStoreUnboundAsync()
    {
        using var store = new ChatStore(":memory:");
        using var webhooks = new TestWebhookClient { FailVerification = true };
        var handler = new McpHandler(store, webhooks);
        store.AddUserMessage(NewMessage("This message must wait for a verified subscription."));

        var response = await CallAsync(handler, "events/subscribe", SubscriptionArguments());
        Equal(-32015, response.GetProperty("error").GetProperty("code").GetInt32());
        Equal("challenge_failed", response.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        True(store.GetSubscription() is null, "Failed verification must not bind the queued message.");
        True(store.GetNextDelivery(DateTimeOffset.UtcNow) is null, "Unverified callbacks must never receive an event.");

        webhooks.FailVerification = false;
        _ = Result(await CallAsync(handler, "events/subscribe", SubscriptionArguments()));
        True(store.GetNextDelivery(DateTimeOffset.UtcNow) is not null, "Successful verification makes the original queued message available.");
        Equal(2, webhooks.VerificationCount);
    }

    private static async Task TwoConversationRoundsAndUnsubscribeAsync()
    {
        using var store = new ChatStore(":memory:");
        using var webhooks = new TestWebhookClient();
        var handler = new McpHandler(store, webhooks);
        var initialize = Result(await CallAsync(handler, "initialize", new { protocolVersion = "2025-03-26" }));
        Equal("2025-03-26", initialize.GetProperty("protocolVersion").GetString());
        True(initialize.GetProperty("capabilities").TryGetProperty("events", out _), "Initialization advertises event support.");
        var negotiated = Result(await CallAsync(handler, "initialize", new { protocolVersion = "unknown-version" }));
        Equal("2025-11-25", negotiated.GetProperty("protocolVersion").GetString());

        var toolList = Result(await CallAsync(handler, "tools/list"));
        var tools = toolList.GetProperty("tools").EnumerateArray().ToDictionary(tool => tool.GetProperty("name").GetString()!);
        True(tools["get_context"].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean(), "Context is a read-only tool.");
        True(!tools["reply"].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean(), "Reply declares its write effect.");
        True(tools["reply"].GetProperty("annotations").GetProperty("idempotentHint").GetBoolean(), "Retrying an identical reply is safe.");
        True(!tools["reply"].GetProperty("annotations").GetProperty("destructiveHint").GetBoolean(), "Reply appends a message.");

        var events = Result(await CallAsync(handler, "events/list")).GetProperty("events");
        Equal(McpHandler.EventName, events[0].GetProperty("name").GetString());
        Equal(store.ChannelId, events[0].GetProperty("inputSchema").GetProperty("properties").GetProperty("channel_id").GetProperty("enum")[0].GetString());

        var subscriptionResult = Result(await CallAsync(handler, "events/subscribe", SubscriptionArguments()));
        var firstSubscription = store.GetSubscription()!;
        Equal(firstSubscription.Id, subscriptionResult.GetProperty("id").GetString());
        True(firstSubscription.RefreshBefore > DateTimeOffset.UtcNow.AddDays(6), "The default subscription lifetime lasts seven days.");
        var renewed = Result(await CallAsync(handler, "events/subscribe", SubscriptionArguments()));
        Equal(firstSubscription.Id, renewed.GetProperty("id").GetString());

        var first = store.AddUserMessage(NewMessage("明日の予定を一つ教えて。"));
        await DeliverNextAsync(store, webhooks);
        var replyArguments = new { request_id = first.Id, text = "午前中に資料を確認します。" };
        var firstReply = ToolPayload(await CallAsync(handler, "tools/call", new { name = "reply", arguments = replyArguments }));
        var repeatedReply = ToolPayload(await CallAsync(handler, "tools/call", new { name = "reply", arguments = replyArguments }));
        Equal(firstReply.GetProperty("reply_id").GetString(), repeatedReply.GetProperty("reply_id").GetString());
        Equal(2, store.ReadMessages().Messages.Count);

        var conflictingReply = Result(await CallAsync(handler, "tools/call", new
        {
            name = "reply", arguments = new { request_id = first.Id, text = "違う最終回答" }
        }));
        True(conflictingReply.GetProperty("isError").GetBoolean(), "A conflicting reply must remain a tool error.");
        Equal(2, store.ReadMessages().Messages.Count);

        var second = store.AddUserMessage(NewMessage("その確認を午後に変更して。", firstReply.GetProperty("reply_id").GetString()));
        var context = ToolPayload(await CallAsync(handler, "tools/call", new
        {
            name = "get_context", arguments = new { request_id = second.Id }
        })).GetProperty("messages");
        Equal(3, context.GetArrayLength());
        Equal("午前中に資料を確認します。", context[1].GetProperty("text").GetString());
        Equal(second.Id, context[2].GetProperty("message_id").GetString());
        Equal(firstReply.GetProperty("reply_id").GetString(), context[2].GetProperty("in_reply_to").GetString());
        await DeliverNextAsync(store, webhooks);
        _ = ToolPayload(await CallAsync(handler, "tools/call", new
        {
            name = "reply", arguments = new { request_id = second.Id, text = "午後に資料を確認します。" }
        }));
        Equal(4, store.ReadMessages().Messages.Count);
        Equal(2, webhooks.Deliveries.Count);
        Equal("evt_" + first.Id, webhooks.Deliveries[0].EventId);
        Equal("evt_" + second.Id, webhooks.Deliveries[1].EventId);

        store.AddUserMessage(NewMessage("解除後には配信しないメッセージ"));
        _ = Result(await CallAsync(handler, "events/unsubscribe", UnsubscribeArguments(CallbackUrl + "/unknown")));
        True(store.GetSubscription() is not null, "Unsubscribing another callback does not remove the current subscription.");
        _ = Result(await CallAsync(handler, "events/unsubscribe", UnsubscribeArguments(CallbackUrl)));
        _ = Result(await CallAsync(handler, "events/unsubscribe", UnsubscribeArguments(CallbackUrl)));
        True(store.GetSubscription() is null, "Unsubscribe is idempotent.");
        True(store.GetNextDelivery(DateTimeOffset.UtcNow) is null, "Unsubscribe stops queued delivery.");
    }

    private static async Task InvalidProtocolRequestsHaveExpectedErrorsAsync()
    {
        using var store = new ChatStore(":memory:");
        using var webhooks = new TestWebhookClient();
        var handler = new McpHandler(store, webhooks);
        string[] invalidRequests =
        [
            "[]", "null", "42",
            """{"jsonrpc":"2.0","id":{},"method":"ping"}""",
            """{"jsonrpc":"1.0","id":1,"method":"ping"}""",
            """{"jsonrpc":"2.0","id":1,"method":42}"""
        ];
        foreach (var request in invalidRequests)
        {
            using var parsed = JsonDocument.Parse(request);
            var response = JsonSerializer.SerializeToElement(await handler.HandleAsync(parsed.RootElement, CancellationToken.None));
            Equal(-32600, response.GetProperty("error").GetProperty("code").GetInt32());
        }

        var notification = JsonSerializer.SerializeToElement(new
        {
            jsonrpc = "2.0", method = "events/subscribe", @params = SubscriptionArguments()
        });
        True(await handler.HandleAsync(notification, CancellationToken.None) is null, "Notifications receive no JSON-RPC response.");
        Equal(0, webhooks.VerificationCount);

        var badParameters = await CallAsync(handler, "ping", new[] { 1 });
        Equal(-32602, badParameters.GetProperty("error").GetProperty("code").GetInt32());
        var unknownMethod = await CallAsync(handler, "missing/method");
        Equal(-32601, unknownMethod.GetProperty("error").GetProperty("code").GetInt32());

        object[] badToolArguments =
        [
            new { name = "unknown", arguments = new { request_id = Guid.NewGuid().ToString("D") } },
            new { name = "reply", arguments = new { request_id = 42, text = "reply" } },
            new { name = "reply", arguments = new { request_id = Guid.NewGuid().ToString("D") } },
            new { name = "get_context", arguments = new { request_id = Guid.NewGuid().ToString("D"), unexpected = true } }
        ];
        foreach (var arguments in badToolArguments)
        {
            var response = await CallAsync(handler, "tools/call", arguments);
            Equal(-32602, response.GetProperty("error").GetProperty("code").GetInt32());
        }
        var unknownRequest = Result(await CallAsync(handler, "tools/call", new
        {
            name = "get_context", arguments = new { request_id = Guid.NewGuid().ToString("D") }
        }));
        True(unknownRequest.GetProperty("isError").GetBoolean(), "An unknown request produces a tool error.");

        var wrongChannel = await CallAsync(handler, "events/subscribe", SubscriptionArguments("different-channel"));
        Equal(-32602, wrongChannel.GetProperty("error").GetProperty("code").GetInt32());
        var invalidSecret = await CallAsync(handler, "events/subscribe", SubscriptionArguments(secret: "whsec_invalid"));
        Equal(-32602, invalidSecret.GetProperty("error").GetProperty("code").GetInt32());
        Equal(0, webhooks.VerificationCount);
        True(store.GetSubscription() is null, "Invalid subscriptions must not change stored state.");
    }

    private static async Task DeliverNextAsync(ChatStore store, TestWebhookClient webhooks)
    {
        var delivery = store.GetNextDelivery(DateTimeOffset.UtcNow)
            ?? throw new InvalidOperationException("Expected a queued delivery.");
        await webhooks.SendAsync(delivery, CancellationToken.None);
        store.MarkDelivered(delivery.EventId);
    }

    private static SendMessageRequest NewMessage(string text, string? inReplyTo = null) =>
        new(Guid.NewGuid().ToString("D"), text, inReplyTo);

    private static object SubscriptionArguments(string channel = McpHandler.SupportedChannel, string secret = TestSecret) => new
    {
        name = McpHandler.EventName,
        arguments = new { channel_id = channel },
        delivery = new { mode = "webhook", url = CallbackUrl, secret }
    };

    private static object UnsubscribeArguments(string url) => new
    {
        name = McpHandler.EventName,
        arguments = new { channel_id = McpHandler.SupportedChannel },
        delivery = new { mode = "webhook", url }
    };

    private static async Task<JsonElement> CallAsync(McpHandler handler, string method, object? parameters = null)
    {
        var request = JsonSerializer.SerializeToElement(new
        {
            jsonrpc = "2.0", id = 1, method, @params = parameters ?? new { }
        });
        var response = await handler.HandleAsync(request, CancellationToken.None);
        return JsonSerializer.SerializeToElement(response);
    }

    private static JsonElement Result(JsonElement response)
    {
        if (response.TryGetProperty("error", out var error))
            throw new InvalidOperationException("Unexpected JSON-RPC error " + error.GetProperty("code").GetInt32());
        return response.GetProperty("result");
    }

    private static JsonElement ToolPayload(JsonElement response)
    {
        var result = Result(response);
        True(!result.GetProperty("isError").GetBoolean(), "Expected a successful tool result.");
        using var parsed = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        return parsed.RootElement.Clone();
    }

    private static void True(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}; received {actual}.");
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T exception)
        {
            return exception;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class TestWebhookClient : WebhookClient
    {
        public bool FailVerification { get; set; }
        public int VerificationCount { get; private set; }
        public List<PendingDelivery> Deliveries { get; } = [];

        public override Task VerifyAsync(Subscription subscription, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            VerificationCount++;
            if (FailVerification)
                throw new WebhookDeliveryException("challenge_failed", false);
            return Task.CompletedTask;
        }

        public override Task SendAsync(PendingDelivery delivery, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Deliveries.Add(delivery);
            return Task.CompletedTask;
        }
    }
}
