using System.IO;
using System.Threading.Channels;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

// Explicit per-launch, local-only and bounded. Callers supply only fixed
// category names, enums, booleans and numeric evidence; never message text,
// identifiers, coordinates, titles, paths, window handles or credentials.
internal sealed class ReactionDiagnostic : IDisposable
{
    private readonly Channel<string> _lines = Channel.CreateBounded<string>(new BoundedChannelOptions(512)
    { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly long _start = Environment.TickCount64;
    private long _recentInput = -10000;
    private int _accepted, _dropped, _lastReportedDrop;
    private readonly Task _writer;
    internal Task Completion => _writer;
    private const int MaxLines = 6000;
    private const long MaxDurationMs = 600000;

    private ReactionDiagnostic(string path,Action<string>? startupReport,string identity)
    {
        _writer = Task.Run(async () =>
        {
            var opened=false;
            try
            {
                await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                opened=true;
                await using var writer = new StreamWriter(stream) { AutoFlush = true };
                Report(startupReport,$"[ReactionDiagnostic] {identity} write-open=ok");
                await writer.WriteLineAsync($"reaction-context schema=2 time=relative-ms max=6000 duration<=10min {identity} openedUtc={DateTimeOffset.UtcNow:O}");
                await foreach (var line in _lines.Reader.ReadAllAsync()) await writer.WriteLineAsync(line);
                await writer.WriteLineAsync($"end accepted={_accepted} dropped={_dropped}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Report(startupReport,$"[ReactionDiagnostic] {identity} {(opened?"write":"write-open")}=failed type={e.GetType().Name}");
                System.Diagnostics.Trace.TraceWarning("Reaction diagnostic could not be written.");
            }
        });
    }

    public static ReactionDiagnostic? Open(string dataDirectory,bool requested=false,Action<string>? startupReport=null,string revision="unknown")
    {
        var environment=ReactionDiagnosticLaunch.EnvironmentEnabled(Environment.GetEnvironmentVariable(ReactionDiagnosticLaunch.EnvironmentVariable));
        var enabled=requested || environment;
        var identity=$"pid={Environment.ProcessId} revision={revision}";
        Report(startupReport,$"[ReactionDiagnostic] {identity} enabled={enabled} argument={requested} environment={environment}");
        if (!enabled) return null;
        try
        {
            var directory = Path.Combine(dataDirectory, "logs");
            Directory.CreateDirectory(directory);
            return new(Path.Combine(directory, "reaction-context.log"),startupReport,identity);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Report(startupReport,$"[ReactionDiagnostic] {identity} directory-open=failed type={e.GetType().Name}");
            return null;
        }
    }

    private static void Report(Action<string>? report,string message)
    {
        if (report is null) return;
        try { report($"{DateTimeOffset.UtcNow:O} {message}"); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    public void Write(string category, string detail)
    {
        var at = Environment.TickCount64 - _start;
        if (at >= MaxDurationMs || _accepted >= MaxLines) { _lines.Writer.TryComplete(); return; }
        if (category is "wheel" or "request" or "commit" or "panel-input") _recentInput = at;
        if (category is "selection" or "occupied" or "render" && at - _recentInput > 2000) return;
        if (_dropped != _lastReportedDrop && _lines.Writer.TryWrite($"{at} dropped-so-far {_dropped}"))
        { ++_accepted; _lastReportedDrop=_dropped; }
        if (_accepted >= MaxLines) { _lines.Writer.TryComplete(); return; }
        if (_lines.Writer.TryWrite($"{at} {category} {detail}")) ++_accepted;
        else ++_dropped;
    }

    public void Dispose() => _lines.Writer.TryComplete();
}
