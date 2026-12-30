using System.IO;
using System.Threading.Channels;

namespace HagoromoChan.Desktop;

// Explicit per-launch, local-only and bounded. Callers supply only fixed
// category names, enums, booleans and numeric evidence; never message text,
// identifiers, coordinates, titles, paths, window handles or credentials.
internal sealed class ReactionDiagnostic : IDisposable
{
    private readonly Channel<string> _lines = Channel.CreateBounded<string>(new BoundedChannelOptions(512)
    { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly long _start = Environment.TickCount64;
    private long _recentInput = -10000;
    private int _accepted;
    private const int MaxLines = 6000;
    private const long MaxDurationMs = 600000;

    private ReactionDiagnostic(string path)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                await using var writer = new StreamWriter(stream) { AutoFlush = true };
                await writer.WriteLineAsync("reaction-context schema=1 time=relative-ms max=6000 duration<=10min");
                await foreach (var line in _lines.Reader.ReadAllAsync()) await writer.WriteLineAsync(line);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.TraceWarning("Reaction diagnostic could not be written."); }
        });
    }

    public static ReactionDiagnostic? Open(string dataDirectory)
    {
        if (Environment.GetEnvironmentVariable("HAGOROMO_REACTION_DIAGNOSTIC") != "1") return null;
        try
        {
            var directory = Path.Combine(dataDirectory, "logs");
            Directory.CreateDirectory(directory);
            return new(Path.Combine(directory, "reaction-context.log"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Write(string category, string detail)
    {
        var at = Environment.TickCount64 - _start;
        if (at >= MaxDurationMs || _accepted >= MaxLines) { _lines.Writer.TryComplete(); return; }
        if (category is "wheel" or "request" or "commit" or "panel-input") _recentInput = at;
        if (category is "selection" or "occupied" or "render" && at - _recentInput > 2000) return;
        ++_accepted;
        _lines.Writer.TryWrite($"{at} {category} {detail}");
    }

    public void Dispose() => _lines.Writer.TryComplete();
}
