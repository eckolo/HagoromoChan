using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HagoromoChan.Relay;

// Separate local binding for the send capability, even when the transport
// is the existing shared tunnel. A reader grant never authorizes a send.
public sealed class CloudSendGrant
{
    public const string FileName = "cloud-send-grant.json";
    private readonly string token;
    public string AccountScope { get; }

    public CloudSendGrant(string scope, string sendToken, string dotToken, string readerToken)
    {
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > 512 || scope != scope.Trim() ||
            scope.Any(char.IsControl) || sendToken is not { Length: 64 } ||
            !sendToken.All(Uri.IsHexDigit) ||
            string.Equals(sendToken, dotToken, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sendToken, readerToken, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid distinct cloud send grant.");
        AccountScope = scope;
        token = sendToken;
    }

    internal string RegistrationBinding => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes("cloud-send\n" + token + "\n" + AccountScope)));

    public static CloudSendGrant? Load(RelaySettings settings, string dotToken, CloudReaderGrant reader)
    {
        var path = Path.Combine(settings.DataDirectory, FileName);
        if (!File.Exists(path)) return null;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Cloud send grant must be a local regular file.");
        using var stream = File.OpenRead(path);
        if (stream.Length > 4096) throw new InvalidDataException("Cloud send grant is too large.");
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            root.EnumerateObject().Select(p => p.Name).OrderBy(x => x).SequenceEqual(new[] { "accountScope", "token" }) == false ||
            !root.TryGetProperty("accountScope", out var scope) || scope.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.String ||
            scope.GetString() != reader.AccountScope)
            throw new InvalidDataException("Invalid cloud send scope.");
        return new(reader.AccountScope, token.GetString()!, dotToken, reader.ConnectionToken);
    }

    // Provision only on the normal local profile, using a separate random
    // binding. Neither provision nor schema advertisement activates sending:
    // a distinct verified send subscription and exact local input are required.
    public static CloudSendGrant? ForRuntime(RelaySettings settings, string dotToken, CloudReaderGrant? reader,
        bool? enabled, string? localRoot = null)
    {
        if (enabled == false || reader?.SharedConnection != true) return null;
        var current = Load(settings, dotToken, reader);
        if (current is not null || enabled is null) return current;
        var localData = localRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData)) throw new InvalidDataException("Local application-data directory unavailable.");
        var local = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localData));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.DataDirectory));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!root.StartsWith(local + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException("Cloud send grant requires a local application-data profile.");
        for (var directory = new DirectoryInfo(root); !directory.FullName.Equals(local,comparison);
             directory = directory.Parent ?? throw new InvalidDataException("Invalid local application-data path."))
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Cloud send grant cannot traverse a linked directory.");
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var grant = new CloudSendGrant(reader.AccountScope, key, dotToken, reader.ConnectionToken);
        var path = Path.Combine(root,FileName);
        var temporary = Path.Combine(root,"cloud-send-grant-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                JsonSerializer.Serialize(stream,new { accountScope = reader.AccountScope, token = key });
                stream.Flush(flushToDisk:true);
            }
            File.Move(temporary,path);
            return grant;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public bool IsStillConfigured(RelaySettings settings,string dotToken,CloudReaderGrant reader)
    {
        try
        {
            var now = Load(settings,dotToken,reader);
            return now is not null && now.AccountScope == AccountScope && now.RegistrationBinding == RegistrationBinding &&
                reader.IsStillConfigured(settings,dotToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { return false; }
    }
}
