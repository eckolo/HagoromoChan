using System.Text.Json;
using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// The MCP tools still transport a string. Only explicitly marked application
// payloads have metadata; ordinary JSON, code samples, and prose stay verbatim.
internal sealed record IncomingConversationText(string Body, ThreadDestination Destination, string? Title, bool IsEnvelope)
{
    internal const int Version = 1;
    internal const string Prefix = "HAGOROMO-MESSAGE\n";

    public static IncomingConversationText Parse(string text)
    {
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
            return new(text, new(true, null), null, false);

        try
        {
            using var json = JsonDocument.Parse(text.AsMemory(Prefix.Length));
            var value = json.RootElement;
            if (value.ValueKind != JsonValueKind.Object)
                throw BadEnvelope();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
                if (!keys.Add(property.Name) || property.Name is not ("version" or "text" or "thread_id" or "thread_title"))
                    throw BadEnvelope();
            if (!value.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var major) || major != Version ||
                !value.TryGetProperty("text", out var body) || body.ValueKind != JsonValueKind.String)
                throw BadEnvelope();

            var id = OptionalString(value, "thread_id");
            var title = OptionalString(value, "thread_title");
            return new(body.GetString()!, string.IsNullOrWhiteSpace(id)
                ? new(true, null) : new(false, id), title, true);
        }
        catch (JsonException)
        {
            throw BadEnvelope();
        }
    }

    private static string? OptionalString(JsonElement value, string property)
    {
        if (!value.TryGetProperty(property, out var field) || field.ValueKind == JsonValueKind.Null)
            return null;
        return field.ValueKind == JsonValueKind.String ? field.GetString() : throw BadEnvelope();
    }

    private static ValidationException BadEnvelope() =>
        new("メッセージの専用JSON形式または版番号が正しくありません。", "invalid_text_format");
}
