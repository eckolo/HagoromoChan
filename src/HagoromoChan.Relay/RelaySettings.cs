using System.Security.Cryptography;
using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

public sealed class RelaySettings
{
    public const int Port = 48732;
    public const string BaseUrl = "http://127.0.0.1:48732";
    public const string ChannelId = "hagoromo-mini";

    public string DataDirectory { get; }
    public int ListenPort { get; } = RuntimeControl.ResolveRelayPort(Port);
    public Uri Endpoint => new UriBuilder(BaseUrl) { Port = ListenPort }.Uri;
    public string TestMarkerPath => Path.Combine(DataDirectory, ".long-message-retrieval");

    public string TokenPath => Path.Combine(DataDirectory, "relay.token");
    public string DatabasePath => Path.Combine(DataDirectory, "conversations.db");

    public RelaySettings()
    {
        var configured = Environment.GetEnvironmentVariable("HAGOROMO_DATA_DIR");
        DataDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HagoromoChan")
            : configured);
    }

    public void EnsureDirectory()
    {
        Directory.CreateDirectory(DataDirectory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(DataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // Validate before any local write and repeat with the relay lock held before
    // creating the marker or opening the database.
    public void GuardBodyRetrievalMode(bool enabled, bool writeMarker = false)
    {
        if (!enabled)
        {
            if (File.Exists(TestMarkerPath))
                throw new InvalidDataException("長文取得の試験用データは通常起動では開けません。");
            return;
        }
        var configured = Environment.GetEnvironmentVariable("HAGOROMO_DATA_DIR");
        var installedDirectory = Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HagoromoChan"));
        if (ListenPort == Port || string.IsNullOrWhiteSpace(configured) ||
            string.Equals(Path.TrimEndingDirectorySeparator(DataDirectory),
                Path.TrimEndingDirectorySeparator(installedDirectory), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("長文取得の試験には別のポートと独立したデータフォルダーを指定してください。");
        if (File.Exists(TestMarkerPath))
            return;
        if (Directory.Exists(DataDirectory) && Directory.EnumerateFileSystemEntries(DataDirectory)
            .Any(path => !Path.GetFileName(path).Equals("relay.lock", StringComparison.Ordinal)))
            throw new InvalidDataException("長文取得の初回試験には空のデータフォルダーを指定してください。");
        if (writeMarker)
        {
            using var marker = new FileStream(TestMarkerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
    }

    public string GetOrCreateToken()
    {
        if (!File.Exists(TokenPath))
        {
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            using var stream = new FileStream(TokenPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(TokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            using var writer = new StreamWriter(stream);
            writer.Write(token);
        }

        return ReadToken();
    }

    public string ReadToken()
    {
        var token = File.ReadAllText(TokenPath).Trim();
        if (token.Length != 64 || !token.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException("ローカル接続キーの形式が不正です。relay.token を確認してください。");
        }
        return token;
    }
}
