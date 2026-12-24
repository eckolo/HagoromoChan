using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HagoromoChan.Relay;

// Deliberate host-side opt-in for a separately authorized reader. This is a
// local connection grant, not evidence that any provider record is readable.
// No credentials are generated automatically or read from the Dot token.
public sealed class CloudReaderGrant
{
    public const string FileName = "cloud-reader-grant.json";
    public const string McpPath = "/cloud-reader/mcp";
    private readonly string token;
    public string AccountScope { get; }
    public bool SharedConnection { get; }

    public CloudReaderGrant(string scope, string readerToken, string dotToken, bool sharedConnection = false)
    {
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > 512 || scope != scope.Trim() ||
            scope.Any(char.IsControl) || readerToken is not { Length: 64 } ||
            !readerToken.All(Uri.IsHexDigit) || string.Equals(readerToken, dotToken, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid distinct cloud reader grant.");
        AccountScope = scope;
        token = readerToken;
        SharedConnection = sharedConnection;
    }

    public bool Matches(string? bearer) => bearer is not null &&
        bearer.StartsWith("Bearer ", StringComparison.Ordinal) && bearer.Length == 71 &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(bearer[7..]), Encoding.ASCII.GetBytes(token));

    public static CloudReaderGrant? Load(RelaySettings settings, string dotToken)
    {
        var path = Path.Combine(settings.DataDirectory, FileName);
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        if (stream.Length > 4096) throw new InvalidDataException("Reader grant is too large.");
        using var doc = JsonDocument.Parse(stream);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            doc.RootElement.EnumerateObject().Count() is not (2 or 3) ||
            !doc.RootElement.TryGetProperty("accountScope", out var scope) || scope.ValueKind != JsonValueKind.String ||
            !doc.RootElement.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Invalid cloud reader grant.");
        var fields = doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
        if (fields.Distinct(StringComparer.Ordinal).Count() != fields.Length ||
            fields.Any(name => name is not ("accountScope" or "token" or "connectionMode")))
            throw new InvalidDataException("Invalid cloud reader grant fields.");
        bool shared = false;
        if (doc.RootElement.TryGetProperty("connectionMode", out var mode))
        {
            if (mode.ValueKind != JsonValueKind.String || mode.GetString() is not ("independent" or "shared"))
                throw new InvalidDataException("Invalid cloud reader connection mode.");
            shared = mode.GetString() == "shared";
        }
        return new(scope.GetString()!, token.GetString()!, dotToken, shared);
    }

    public bool IsStillConfigured(RelaySettings settings, string dotToken)
    {
        try
        {
            var current = Load(settings, dotToken);
            return current is not null && current.AccountScope == AccountScope &&
                current.SharedConnection == SharedConnection && current.Matches("Bearer " + token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { return false; }
    }

    // Only the dedicated stdio proxy uses this to supply HTTP authorization;
    // never return it through JSON-RPC or mention it in diagnostic output.
    internal string ConnectionToken => token;
}
