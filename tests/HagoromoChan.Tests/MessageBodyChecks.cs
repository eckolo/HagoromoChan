using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using HagoromoChan.Relay;
using HagoromoChan.Contracts;

internal static class MessageBodyChecks
{
    public static void BoundedLosslessPages()
    {
        const int budget = 8192;
        var requestId = Guid.NewGuid().ToString("D");
        var original = string.Concat(Enumerable.Repeat("ASCII 日本語 😀 \" \\ \u0001\r\n", 5500)) + "最後の確認語";
        var joined = new StringBuilder();
        var offset = 0;
        do
        {
            var page = MessageBodyPages.Read(requestId, original, offset, budget);
            var retry = MessageBodyPages.Read(requestId, original, offset, budget);
            if (page != retry || page.offset != offset || page.request_id != requestId ||
                page.total_code_units != original.Length || page.text.Length == 0 ||
                MessageBodyPages.EncodedContentBytes(page) > budget || char.IsHighSurrogate(page.text[^1]))
                throw new Exception("Body page violated its size, retry, or text-boundary contract.");

            using var wire = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(MessageBodyPages.EncodeContent(page)));
            var payload = wire.RootElement.GetProperty("content")[0].GetProperty("text").GetString()!;
            if (JsonSerializer.Deserialize<MessageBodyPages.Page>(payload) != page)
                throw new Exception("The MCP envelope changed the body fragment.");

            joined.Append(page.text);
            if (page.next_offset is null)
                break;
            if (page.next_offset != offset + page.text.Length)
                throw new Exception("The next cursor lost or repeated source text.");
            offset = page.next_offset.Value;
        } while (offset < original.Length);

        if (joined.ToString() != original)
            throw new Exception("Reassembling pages changed the original message.");

        Reject(() => MessageBodyPages.Read(requestId, "a😀b", 2, budget), "invalid_body_offset");
        Reject(() => MessageBodyPages.Read(requestId, "a😀b", 4, budget), "invalid_body_offset");
        Reject(() => MessageBodyPages.Read(requestId, "😀", 0, 1), "body_page_budget_too_small");
    }

    public static void ReferenceWorkflow()
    {
        var id = Guid.NewGuid().ToString("D");
        var original = string.Concat(Enumerable.Repeat("日本語😀\r\n", 13500)) + "末尾";
        var request = new SendMessageRequest(id, original, null) { Thread = new(true, null) };
        using var legacy = new ChatStore(":memory:");
        using var webhooks = new WebhookClient();
        using var enabled = new ChatStore(":memory:", bodyRetrievalEnabled: true);
        var legacyHandler = new McpHandler(legacy, webhooks);
        var handler = new McpHandler(enabled, webhooks);
        enabled.SaveSubscription(TrialSubscription);

        if (Call(legacyHandler, "tools/list", new { }).GetProperty("result").GetProperty("tools")
                .EnumerateArray().Any(tool => tool.GetProperty("name").GetString() == "get_message_chunk"))
            throw new Exception("The old connection must not advertise unapproved body retrieval.");

        var oldRejected = false;
        try { legacy.AddUserMessage(request); }
        catch (ValidationException) { oldRejected = true; }
        if (!oldRejected || legacy.ReadMessages().Messages.Count != 0)
            throw new Exception("The unsupported path must not store a long outgoing request.");

        var ordinary = enabled.AddUserMessage(new(Guid.NewGuid().ToString("D"), "いつもの短文", null)
            { Thread = new(true, null) });
        var longRow = enabled.AddUserMessage(request);
        if (enabled.AddUserMessage(request) != longRow)
            throw new Exception("Concurrent transport retries must refer to a single original row.");
        if (ordinary.Thread?.ThreadId == longRow.Thread?.ThreadId)
            throw new Exception("The separate-thread test fixture is invalid.");

        var sub = new Subscription("synthetic", "https://example.test/", "unused", DateTimeOffset.UtcNow.AddDays(1));
        PendingDelivery Delivery(ChatMessage message, bool supportsReference) =>
            new("evt_" + message.Id, message, sub, 0, [message], AllowBodyReference: supportsReference);
        using var compact = JsonDocument.Parse(WebhookClient.CreateEventBody(Delivery(ordinary, true)));
        using var originalNormal = JsonDocument.Parse(WebhookClient.CreateEventBody(Delivery(ordinary, false)));
        var optInData = compact.RootElement.GetProperty("data");
        var normalData = originalNormal.RootElement.GetProperty("data");
        if (normalData.TryGetProperty("body_retrieval_version", out _) ||
            optInData.GetProperty("body_retrieval_version").GetInt32() != 1 ||
            optInData.TryGetProperty("body_total_code_units", out _) ||
            normalData.EnumerateObject().Any(p => optInData.GetProperty(p.Name).GetRawText() != p.Value.GetRawText()))
            throw new Exception("An ordinary message must keep its original text and addressing.");
        var eventBytes = WebhookClient.CreateEventBody(Delivery(longRow, true));
        using var notice = JsonDocument.Parse(eventBytes);
        var eventData = notice.RootElement.GetProperty("data");
        if (eventBytes.Length > 256 * 1024 ||
            notice.RootElement.GetProperty("eventId").GetString() != "evt_" + id ||
            eventData.GetProperty("request_id").GetString() != id ||
            eventData.GetProperty("text").GetString() != "" ||
            eventData.GetProperty("body_retrieval_version").GetInt32() != 1 ||
            eventData.GetProperty("body_total_code_units").GetInt32() != original.Length ||
            !eventBytes.AsSpan().SequenceEqual(WebhookClient.CreateEventBody(Delivery(longRow, true))))
            throw new Exception("Reference event escaped its budget or changed its identity on retry.");

        var context = Content(Call(handler, "tools/call", new
        {
            name = "get_context", arguments = new { request_id = id }
        })).GetProperty("messages")[0];
        if (!context.GetProperty("text_truncated").GetBoolean() ||
            context.GetProperty("body_total_code_units").GetInt32() != original.Length)
            throw new Exception("A referenced body must not silently return a partial instruction.");

        var crossThread = Call(handler, "tools/call", new
        {
            name = "get_message_chunk",
            arguments = new { request_id = id, message_id = ordinary.Id, offset = 0 }
        }).GetProperty("result");
        if (!crossThread.GetProperty("isError").GetBoolean())
            throw new Exception("Body retrieval must not reach a different conversation.");

        var firstPage = Content(Call(handler, "tools/call", new
        {
            name = "get_message_chunk", arguments = new { request_id = id, message_id = id, offset = 0 }
        })).Deserialize<MessageBodyPages.Page>()!;
        var retryOffset = firstPage.next_offset ?? throw new Exception("The test needs multiple pages.");
        MessageBodyPages.Page ReadAt(int offset) => Content(Call(handler, "tools/call", new
        {
            name = "get_message_chunk", arguments = new { request_id = id, message_id = id, offset }
        })).Deserialize<MessageBodyPages.Page>()!;
        // Simulate a bad second response (tail absent) before retrying the same cursor.
        var intact = ReadAt(retryOffset);
        var incomplete = intact with { text = intact.text[..^1] };
        bool Continuous(MessageBodyPages.Page page, int expected) =>
            page.offset == expected && page.request_id == id && page.message_id == id &&
            page.total_code_units == original.Length &&
            (page.next_offset ?? page.total_code_units) == expected + page.text.Length;
        if (Continuous(incomplete, retryOffset) || ReadAt(retryOffset) != intact ||
            !Continuous(intact, retryOffset) || enabled.ReadMessages().Messages.Count != 2)
            throw new Exception("A truncated fragment must fail its extent check and resume without adding a row.");

        var assembled = new StringBuilder();
        int? next = 0;
        while (next is int offset)
        {
            var fragment = ReadAt(offset);
            if (!Continuous(fragment, offset) || fragment.text.Length == 0)
                throw new Exception("A chunk returned content for the wrong position or message.");
            assembled.Append(fragment.text);
            next = fragment.next_offset;
        }
        if (assembled.ToString() != original)
            throw new Exception("MCP did not deliver the complete source.");
        var reply = enabled.AddReply(id, "元の発言への返信");
        if (reply.InReplyTo != id || reply.Thread?.ThreadId != longRow.Thread?.ThreadId ||
            enabled.ReadMessages().Messages.Count != 3)
            throw new Exception("Retrieval must not add history rows or change reply membership.");

        static JsonElement Call(McpHandler mcp, string method, object parameters)
        {
            var rpc = JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id = 1, method, @params = parameters });
            return JsonSerializer.SerializeToElement(mcp.HandleAsync(rpc, CancellationToken.None).GetAwaiter().GetResult());
        }

        static JsonElement Content(JsonElement rpc)
        {
            var result = rpc.GetProperty("result");
            if (result.GetProperty("isError").GetBoolean())
                throw new Exception(result.ToString());
            using var json = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
            return json.RootElement.Clone();
        }
    }

    public static void ExistingSubscriptionNegotiation()
    {
        var directory = Path.Combine(Path.GetTempPath(), "HagoromoChan-body-protocol-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var db = Path.Combine(directory, "test.db");
            using var callback = new SuccessfulVerification();
            var diagnostics = new RecordingSubscriptionLogger();
            const string endpoint = "https://example.test/chatgpt";
            var expectedId = "";
            var requestId = Guid.NewGuid().ToString("D");
            var shortId = Guid.NewGuid().ToString("D");
            var body = new string('漢', 48000);

            using (var baseStore = new ChatStore(db))
                expectedId = Subscribe(baseStore, new { channel_id = baseStore.ChannelId }).GetProperty("result").GetProperty("id").GetString()!;

            using (var candidate = new ChatStore(db, bodyRetrievalEnabled: true))
            {
                if (candidate.CanAcceptExtendedBodies() || candidate.GetSubscription()?.Id != expectedId)
                    throw new Exception("An existing subscription must open unchanged, without capability.");
                diagnostics.Entries.Clear();
                var invalid = Subscribe(candidate, new { channel_id = candidate.ChannelId, body_retrieval_version = 2 });
                if (!invalid.TryGetProperty("error", out _) || candidate.CanAcceptExtendedBodies())
                    throw new Exception("An unsupported protocol must not activate long sends.");
                if (diagnostics.Entries.Count != 2 || !diagnostics.Entries[0].Contains("received") ||
                    !diagnostics.Entries[1].Contains("rpc-error") || !diagnostics.Entries[1].Contains("-32602"))
                    throw new Exception("Rejected subscription parameters must log arrival and RPC status.");
                diagnostics.Entries.Clear();
                var updated = Subscribe(candidate, new { channel_id = candidate.ChannelId, body_retrieval_version = 1 });
                if (!candidate.CanAcceptExtendedBodies() ||
                    updated.GetProperty("result").GetProperty("id").GetString() != expectedId)
                    throw new Exception("An enabled receiver must reuse the exact same subscription identity.");
                if (diagnostics.Entries.Count != 3 || !diagnostics.Entries[0].Contains("received") ||
                    !diagnostics.Entries[1].Contains("verifying-callback") || !diagnostics.Entries[2].Contains("saved") ||
                    diagnostics.Entries.Any(entry => entry.Contains(endpoint) || entry.Contains("whsec_")))
                    throw new Exception("Subscription diagnostics must show the stages without exposing callback details.");
                candidate.AddUserMessage(new(requestId, body, null) { Thread = new(true, null) });
            }

            using (var candidate = new ChatStore(db, bodyRetrievalEnabled: true))
            {
                var longPending = candidate.GetNextDelivery(DateTimeOffset.UtcNow);
                if (longPending?.EventId != "evt_" + requestId || !longPending.AllowBodyReference)
                    throw new Exception("Long-message capability must survive a normal restart.");
                var withdrawn = Subscribe(candidate, new { channel_id = candidate.ChannelId });
                if (!withdrawn.TryGetProperty("result", out _) || candidate.CanAcceptExtendedBodies() ||
                    candidate.GetNextDelivery(DateTimeOffset.UtcNow) is not null)
                    throw new Exception("Removing the capability must hold the pending long request.");
                candidate.AddUserMessage(new(shortId, "通常の発言", null));
                var shortPending = candidate.GetNextDelivery(DateTimeOffset.UtcNow);
                if (shortPending?.EventId != "evt_" + shortId || shortPending.AllowBodyReference)
                    throw new Exception("A held long request must not block ordinary messages.");
                candidate.MarkDelivered(shortPending.EventId);
                var resumed = Subscribe(candidate, new { channel_id = candidate.ChannelId, body_retrieval_version = 1 });
                var longAgain = candidate.GetNextDelivery(DateTimeOffset.UtcNow);
                if (!resumed.TryGetProperty("result", out _) || longAgain?.EventId != longPending.EventId ||
                    longAgain.Message.Text != body || longAgain.Message.Thread != longPending.Message.Thread)
                    throw new Exception("Renewal must resume the same original message with its existing thread.");
                candidate.MarkDelivered(longAgain.EventId);
                candidate.AddReply(requestId, "確認済み");
                Subscribe(candidate, new { channel_id = candidate.ChannelId });
            }

            using var rolledBack = new ChatStore(db);
            if (rolledBack.GetSubscription()?.Id != expectedId ||
                rolledBack.ReadMessages().Messages.Single(x => x.Id == requestId).Text != body ||
                rolledBack.GetNextDelivery(DateTimeOffset.UtcNow) is not null)
                throw new Exception("The ordinary mode must retain completed conversations after rollback.");

            JsonElement Subscribe(ChatStore store, object arguments)
            {
                var rpc = JsonSerializer.SerializeToElement(new
                {
                    jsonrpc = "2.0", id = 9, method = "events/subscribe", @params = new
                    {
                        name = "message.created", arguments, delivery = new
                        {
                            mode = "webhook", url = endpoint, secret = "whsec_" + Convert.ToBase64String(new byte[32])
                        }
                    }
                });
                return JsonSerializer.SerializeToElement(new McpHandler(store, callback, diagnostics)
                    .HandleAsync(rpc, CancellationToken.None).GetAwaiter().GetResult());
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class RecordingSubscriptionLogger : ILogger<McpHandler>
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add(formatter(state, exception));
    }

    private sealed class SuccessfulVerification : WebhookClient
    {
        public override Task VerifyAsync(Subscription subscription, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private static Subscription TrialSubscription => new("synthetic", "https://example.test/", "unused",
        DateTimeOffset.UtcNow.AddDays(1)) { BodyRetrievalProtocol = ConversationTextLimits.BodyRetrievalVersion };

    public static void LoopbackSubmission() => CheckLoopbackSubmission().GetAwaiter().GetResult();

    private static async Task CheckLoopbackSubmission()
    {
        using var enabled = new ChatStore(":memory:", bodyRetrievalEnabled: true);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(enabled);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0);
            k.Limits.MaxRequestBodySize = ConversationTextLimits.LegacyHttpRequestBytes;
        });
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            MessageSubmission.ApplyBodyLimit(context, enabled);
            try { await next(context); }
            catch (ValidationException)
            {
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            }
        });
        MessageSubmission.MapRoutes(app);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                { BaseAddress = new Uri(app.Urls.Single()) };
            var original = new string('漢', 50000) + "最後😀";
            var request = new SendMessageRequest(Guid.NewGuid().ToString("D"), original, null)
                { Thread = new(true, null) };
            if (ConversationTextLimits.CanSend(request, null) ||
                ConversationTextLimits.CanSend(request, enabled.GetStatus()))
                throw new Exception("Unknown or inactive capability must retain the longer text without sending.");

            using var noSubscription = await client.PostAsJsonAsync(ConversationMessageRoutes.Threaded, request);
            if (noSubscription.StatusCode != HttpStatusCode.RequestEntityTooLarge || enabled.ReadMessages().Messages.Count != 0)
                throw new Exception($"A direct POST must not queue an extended message without a subscriber: {noSubscription.StatusCode}.");

            enabled.SaveSubscription(TrialSubscription);
            var status = enabled.GetStatus();
            if (!ConversationTextLimits.CanSend(request, status) ||
                ConversationTextLimits.CanSend(request, status with { BodyRetrievalProtocol = 2 }))
                throw new Exception("Only the supported advertised retrieval protocol enables long sends.");
            using var accepted = await client.PostAsJsonAsync(ConversationMessageRoutes.Threaded, request);
            accepted.EnsureSuccessStatusCode();
            var row = await accepted.Content.ReadFromJsonAsync<ChatMessage>();
            if (row?.Id != request.RequestId || row.Text != original)
                throw new Exception("The local HTTP path did not retain the original long body.");

            var tooLarge = request with { RequestId = Guid.NewGuid().ToString("D"), Text = new string('漢', 180000) };
            using var rejected = await client.PostAsJsonAsync(ConversationMessageRoutes.Threaded, tooLarge);
            if (rejected.StatusCode != HttpStatusCode.RequestEntityTooLarge ||
                ConversationTextLimits.CanSend(tooLarge, status) || enabled.ReadMessages().Messages.Count != 1)
                throw new Exception("The serialized request limit must reject without creating another row.");
        }
        finally { await app.StopAsync(); }
    }

    private static void Reject(Action read, string expected)
    {
        try
        {
            read();
        }
        catch (ValidationException ex) when (ex.Message == expected)
        {
            return;
        }
        throw new Exception($"Expected {expected}.");
    }
}
