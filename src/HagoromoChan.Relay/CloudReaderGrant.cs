using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HagoromoChan.Relay;

// Deliberate host-side opt-in for a separately authorized reader. This is a
// local connection grant, not evidence that any provider record is readable.
// Normal startup provisions a distinct local binding; an active verified reader subscription is still required.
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

    // Normal profile configuration owns the capability. Discovering its schema is
    // independent of this grant; only a verified callback can attach a reader.
    // The current launcher supplies its effective enabled setting (default true).
    // Null is only legacy launcher compatibility; false never modifies a grant.
    public static CloudReaderGrant? ForRuntime(RelaySettings settings, string dotToken, bool? enabled, string? localRoot = null)
    {
        if (enabled == false) return null;
        var current = Load(settings, dotToken);
        if (enabled is null || current?.SharedConnection == true) return current;

        // Provision new credentials only under the user's local application data;
        // a custom synchronized/repository data path must not receive a new grant.
        var localData = localRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
            throw new InvalidDataException("Local application-data directory is unavailable.");
        var local = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localData));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.DataDirectory));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!root.StartsWith(local + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException("Cloud reader grant requires a local application-data profile.");

        for (var directory = new DirectoryInfo(root); !directory.FullName.Equals(local, comparison);
             directory = directory.Parent ?? throw new InvalidDataException("Invalid local application-data path."))
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Cloud reader grant must not traverse a linked data directory.");

        // The enabled normal profile creates / converts the binding,
        // retaining its previous scope. In a different account use a new scope.
        var scope = current?.AccountScope ?? ("reader-" + Guid.NewGuid().ToString("N"));
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var next = new CloudReaderGrant(scope, key, dotToken, sharedConnection: true);
        var path = Path.Combine(settings.DataDirectory, FileName);
        var temporary = Path.Combine(settings.DataDirectory, "cloud-reader-grant-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                JsonSerializer.Serialize(stream, new { accountScope = scope, token = key, connectionMode = "shared" });
                stream.Flush(flushToDisk: true);
            }
            // Under the normal relay process lock. Do not overwrite an unexpected
            // concurrent change or invalid file; leave the working Dot unaffected.
            if (current is null)
                File.Move(temporary, path);
            else
            {
                if (!current.IsStillConfigured(settings, dotToken))
                    throw new IOException("Existing reader grant changed during initialization.");
                File.Replace(temporary, path, null);
            }
            return next;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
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

    // Discard old registrations on account-scope, connection mode, or key change.
    internal string RegistrationBinding => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(token + "\n" + AccountScope + "\n" + (SharedConnection ? "shared" : "independent"))));
}
