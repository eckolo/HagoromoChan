using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace HagoromoChan.Contracts;

// Local, current-user-only control plane. Never put conversation data or credentials here.
public enum RuntimeCommand : byte { Stop = 1, Restart = 2, RestartDesktop = 3, RestartTunnel = 4 }

public sealed record RuntimeSnapshot(string Session, string Phase, int? DesktopPid,
    int? RelayPid, bool RelayReady, int? TunnelPid, bool TunnelReady, string TunnelState,
    string? Problem, DateTimeOffset ObservedAt)
{
    public string? Profile { get; init; }
    public string? SettingsBaseFile { get; init; }
    public string? SettingsProfileFile { get; init; }
}

public static class RuntimeControl
{
    public const string ManagedAttachmentSetting = "--managed-attachments";
    public const string ManagedCloudConversationsSetting = "--managed-cloud-conversations";
    public const string ManagedAssistantContextSetting = "--managed-assistant-context";
    public const string ManagedAssistantAutomaticSetting = "--managed-assistant-context-automatic";
    public const string AssistantContextAutomaticVariable = "HAGOROMO_MANAGED_ASSISTANT_CONTEXT_AUTOMATIC";
    public const string ProfileNameVariable = "HAGOROMO_MANAGED_PROFILE";
    public const string AssistantContextVariable = "HAGOROMO_MANAGED_ASSISTANT_CONTEXT";

    public static string[] ManagedRelayArguments(RuntimeProfile profile)
    {
        string[] original = [ManagedAttachmentSetting, profile.AttachmentsEnabled ? "on" : "off",
            ManagedCloudConversationsSetting, profile.CloudConversationsEnabled ? "on" : "off"];
        // Keep the default command byte-for-byte compatible with older relays.
        if (!profile.AssistantContextEnabled) return original;
        string[] context = [..original, ManagedAssistantContextSetting, "on"];
        return profile.AssistantContextAutomaticEnabled ? [..context, ManagedAssistantAutomaticSetting, "on"] : context;
    }

    // Legacy launchers never opt into the new facility.
    public static bool TryParseManagedRelayArguments(string[] args, out bool attachments,
        out bool? cloudConversations, out bool assistantContext)
        => TryParseManagedRelayArguments(args, out attachments, out cloudConversations, out assistantContext, out _);

    public static bool TryParseManagedRelayArguments(string[] args, out bool attachments,
        out bool? cloudConversations, out bool assistantContext, out bool assistantAutomatic)
    {
        attachments = assistantContext = assistantAutomatic = false; cloudConversations = null;
        if (args is [ManagedAttachmentSetting, "on" or "off"])
        { attachments = args[1] == "on"; return true; }
        if (args is [ManagedAttachmentSetting, "on" or "off", ManagedCloudConversationsSetting, "on" or "off" or "inherit"] ||
            args is [ManagedAttachmentSetting, "on" or "off", ManagedCloudConversationsSetting, "on" or "off" or "inherit",
                ManagedAssistantContextSetting, "on" or "off"] ||
            args is [ManagedAttachmentSetting, "on" or "off", ManagedCloudConversationsSetting, "on" or "off" or "inherit",
                ManagedAssistantContextSetting, "on", ManagedAssistantAutomaticSetting, "on" or "off"])
        {
            attachments = args[1] == "on";
            cloudConversations = args[3] switch { "on" => true, "off" => false, _ => null };
            assistantContext = args.Length >= 6 && args[5] == "on";
            assistantAutomatic = args.Length == 8 && args[7] == "on"; return true;
        }
        return false;
    }
    public const string SessionVariable = "HAGOROMO_MANAGED_SESSION";
    public const string StopVariable = "HAGOROMO_STOP_EVENT";
    public const string PipeVariable = "HAGOROMO_CONTROL_PIPE";
    public const string StatusFile = "runtime-status.json";
    public const string LockFile = "launcher.lock";

    public static string DataDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("HAGOROMO_DATA_DIR");
        return Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HagoromoChan")
            : configured);
    }

    public static string PipeName(string directory)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (OperatingSystem.IsWindows()) normalized = normalized.ToUpperInvariant();
        return "HagoromoChan-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..32];
    }

    // Standard Windows command-line escaping, including paths with spaces and trailing backslashes.
    public static string QuoteWindowsArgument(string value)
    {
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\') { slashes++; continue; }
            if (ch == '"') { result.Append('\\', slashes * 2 + 1); result.Append('"'); }
            else { result.Append('\\', slashes); result.Append(ch); }
            slashes = 0;
        }
        result.Append('\\', slashes * 2).Append('"');
        return result.ToString();
    }

    // tunnel-client v0.0.21 parseCommandArgv is NOT the Windows argv parser.
    // Backslashes escape the next character even inside double quotes.
    // Preserve every separator before ChildProcess.Start performs the separate
    // outer Windows command-line quoting.
    public static string BuildTunnelStdioCommand(string executable)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        return "\"" + executable.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal) + "\" --mcp-stdio";
    }

    public static bool IsCurrentSnapshot(RuntimeSnapshot? snapshot, string session, DateTimeOffset now) =>
        snapshot is not null && snapshot.Session == session &&
        now - snapshot.ObservedAt >= TimeSpan.FromSeconds(-2) &&
        now - snapshot.ObservedAt < TimeSpan.FromSeconds(12);

    public static async Task<bool> SendAsync(string pipe, RuntimeCommand command, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
        return await ExchangeCommandAsync(client, command, timeout.Token).ConfigureAwait(false);
    }

    // Connection ownership, OS permissions and timeouts remain with the caller.
    public static async Task<bool> ExchangeCommandAsync(Stream connection, RuntimeCommand command, CancellationToken token)
    {
        await connection.WriteAsync(new byte[] { (byte)command }, token).ConfigureAwait(false);
        await connection.FlushAsync(token).ConfigureAwait(false);
        var buffer = new byte[1];
        return await connection.ReadAsync(buffer, token).ConfigureAwait(false) == 1 && buffer[0] == 1;
    }

    public static async Task ReceiveCommandAsync(Stream connection, RuntimeCommandAdmission admission, CancellationToken token)
    {
        var buffer = new byte[1];
        var accepted = await connection.ReadAsync(buffer, token).ConfigureAwait(false) == 1 &&
            Enum.IsDefined((RuntimeCommand)buffer[0]) && admission.TryAccept((RuntimeCommand)buffer[0]);
        await connection.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, token).ConfigureAwait(false);
        await connection.FlushAsync(token).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    public static IDisposable? WatchStop(Action stop)
    {
        var name = Environment.GetEnvironmentVariable(StopVariable);
        if (string.IsNullOrEmpty(name)) return null;
        // If the manager died before the child opened its event, fail closed.
        var handle = EventWaitHandle.OpenExisting(name);
        try
        {
            var registration = ThreadPool.RegisterWaitForSingleObject(handle,
                (_, _) => stop(), null, Timeout.Infinite, executeOnlyOnce: true);
            return new StopRegistration(handle, registration);
        }
        catch { handle.Dispose(); throw; }
    }

    private sealed class StopRegistration(EventWaitHandle handle, RegisteredWaitHandle registration) : IDisposable
    {
        public void Dispose()
        {
            registration.Unregister(null);
            handle.Dispose();
        }
    }
}


// Accept at most one control request until processing completes, even if it
// has already left the queue. A full queue does not claim the pending slot.
public sealed class RuntimeCommandAdmission(Func<RuntimeCommand, bool> tryEnqueue)
{
    private int _pending;

    internal bool TryAccept(RuntimeCommand command)
    {
        if (Interlocked.CompareExchange(ref _pending, 1, 0) != 0) return false;
        if (tryEnqueue(command)) return true;
        Complete();
        return false;
    }

    public void Complete() => Interlocked.Exchange(ref _pending, 0);
}
