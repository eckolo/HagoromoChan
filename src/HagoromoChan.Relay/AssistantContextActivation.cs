using HagoromoChan.Contracts;

namespace HagoromoChan.Relay;

// A fresh local epoch is minted by explicit startup opt-in, never MCP.
// A detected revocation (including malformed settings or changed data root)
// latches OFF until the relay is restarted with a valid opt-in.
internal sealed class AssistantContextActivation(bool requested, Func<bool> stillConfigured)
{
    private readonly object gate = new();
    private Guid? epoch = requested ? Guid.NewGuid() : null;

    public Guid? Current()
    {
        lock (gate)
        {
            if (epoch is null) return null;
            try { if (!stillConfigured()) epoch = null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            { epoch = null; }
            return epoch;
        }
    }
    public void Revoke() { lock (gate) epoch = null; }

    public static bool MatchesProfile(string localRoot, string? name, string? legacyRoot, string expectedRoot, bool requireAutomatic=false) =>
        RuntimeProfile.Resolve(localRoot, name, legacyRoot) is { AssistantContextEnabled: true } profile &&
        (!requireAutomatic || profile.AssistantContextAutomaticEnabled) &&
        string.Equals(Path.TrimEndingDirectorySeparator(profile.Root), Path.TrimEndingDirectorySeparator(expectedRoot),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
