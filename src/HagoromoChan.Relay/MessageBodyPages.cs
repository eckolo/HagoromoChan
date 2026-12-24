using System.Text.Json;

namespace HagoromoChan.Relay;

// Size the encoded MCP content block, not the unescaped message text.
// The outer JSON-RPC envelope still needs room and is budgeted by the caller.
public static class MessageBodyPages
{
    public sealed record Page(
        string request_id, string message_id, int offset, int total_code_units, string text, int? next_offset);

    public static Page Read(string requestId, string text, int offset, int contentByteBudget,
        string? messageId = null)
    {
        if (offset < 0 || offset >= text.Length || !IsBoundary(text, offset))
            throw new ValidationException("invalid_body_offset");
        if (contentByteBudget < 1)
            throw new ArgumentOutOfRangeException(nameof(contentByteBudget));

        // Text cannot encode to fewer bytes than its UTF-16 length. Limit work
        // before serialization, then measure the actual nested JSON.
        var high = offset + Math.Min(contentByteBudget, text.Length - offset);
        var low = offset + 1;
        Page? best = null;
        if (high == text.Length)
        {
            var complete = MakePage(text.Length);
            if (EncodedContentBytes(complete) <= contentByteBudget)
                return complete;
            high--;
        }

        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var end = IsBoundary(text, middle) ? middle : middle - 1;
            if (end == offset)
            {
                low = middle + 1;
                continue;
            }

            var page = MakePage(end);
            if (EncodedContentBytes(page) <= contentByteBudget)
            {
                best = page;
                low = middle + 1;
            }
            else
            {
                high = end - 1;
            }
        }

        return best ?? throw new ValidationException("body_page_budget_too_small");

        Page MakePage(int end) => new(requestId, messageId ?? requestId, offset, text.Length,
            text[offset..end], end == text.Length ? null : end);
    }

    public static object EncodeContent(Page page) => new
    {
        content = new[] { new { type = "text", text = JsonSerializer.Serialize(page) } },
        isError = false
    };

    public static int EncodedContentBytes(Page page) =>
        JsonSerializer.SerializeToUtf8Bytes(EncodeContent(page)).Length;

    private static bool IsBoundary(string value, int index) =>
        index == 0 || index == value.Length ||
        !(char.IsHighSurrogate(value[index - 1]) && char.IsLowSurrogate(value[index]));
}
