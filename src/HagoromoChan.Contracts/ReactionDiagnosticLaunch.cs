using System.Text.Json;

namespace HagoromoChan.Contracts;

// Explicit launch intent is carried through argv as well as a fixed
// environment indicator. Only booleans and validated build identity enter logs.
public static class ReactionDiagnosticLaunch
{
    public const string Argument = "--reaction-diagnostic";
    public const string EnvironmentVariable = "HAGOROMO_REACTION_DIAGNOSTIC";
    public static bool EnvironmentEnabled(string? value) => value == "1";

    public static string[] DesktopArguments(bool enabled) => enabled ? [Argument] : [];
    public static string? DesktopEnvironment(bool enabled) => enabled ? "1" : null;

    public static string ReadBuildRevision(string installationDirectory)
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(installationDirectory,"build-info.json"));
            if (stream.Length > 16384) return "unknown";
            using var reader = new StreamReader(stream,detectEncodingFromByteOrderMarks:true);
            using var json = JsonDocument.Parse(reader.ReadToEnd());
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("Revision",out var revision) ||
                revision.ValueKind != JsonValueKind.String) return "unknown";
            var value=revision.GetString();
            return value is {Length:40 or 64} && value.All(Uri.IsHexDigit) ? value.ToLowerInvariant() : "unknown";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return "unknown"; }
    }
}

public sealed record RuntimeLaunchArguments(string? Control,string? Profile,bool ReactionDiagnostic)
{
    public static bool TryParse(string[] args,out RuntimeLaunchArguments? result)
    {
        result=null;
        string? control=args.Length>0 && args[0] is "--stop" or "--restart" or "--restart-desktop" or "--restart-tunnel" ? args[0] : null;
        string? profile=null;
        bool diagnostic=false;
        for(int i=control is null ? 0 : 1;i<args.Length;i++)
        {
            if (args[i]=="--profile" && profile is null && i+1<args.Length && !args[i+1].StartsWith("--",StringComparison.Ordinal))
                profile=args[++i];
            else if (args[i]==ReactionDiagnosticLaunch.Argument && control is null && !diagnostic)
                diagnostic=true;
            else return false;
        }
        result=new(control,profile,diagnostic);
        return true;
    }
}
