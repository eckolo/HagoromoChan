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
        if (compact.RootElement.GetRawText() != originalNormal.RootElement.GetRawText())
            throw new Exception("The ordinary event must keep its exact wire shape.");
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

    private static Subscription TrialSubscription => new("synthetic", "https://example.test/", "unused",
        DateTimeOffset.UtcNow.AddDays(1));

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
            if (noSubscription.StatusCode != HttpStatusCode.BadRequest || enabled.ReadMessages().Messages.Count != 0)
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
