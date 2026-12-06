using System.Text;
using System.Text.Json;
using HagoromoChan.Relay;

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
