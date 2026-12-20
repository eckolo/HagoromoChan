using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace HagoromoChan.Desktop;

internal sealed record IdleMotionCandidateTrace(string Motion, int Weight, long SharedRemainingMs,
    long IndividualRemainingMs, bool? HasArtwork);

internal sealed record IdleMotionDrawTrace(long TickMs, long DueMs, bool Unread, int Slot, int TotalSlots,
    int StillWeight, IdleMotionCandidateTrace[] Candidates, string? Choice);

// Optional, local-only diagnostics. A render record signifies the first frame
// was submitted to WPF, not that a monitor displayed it.
internal sealed class IdleMotionTrace(TextWriter output, int maxRecords = 4096) : IDisposable
{
    internal const string EnvironmentVariable = "HAGOROMO_IDLE_MOTION_TRACE";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private int _written;
    private long _sequence;
    private (long Id, long Tick)? _pendingFrame;
    private bool _stopped;

    internal static IdleMotionTrace? Start(string dataDirectory)
    {
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) != "1") return null;
        try
        {
            var dir = Path.Combine(dataDirectory, "diagnostics");
            Directory.CreateDirectory(dir);
            var name = $"idle-motion-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}.jsonl";
            var stream = new FileStream(Path.Combine(dir, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            var trace = new IdleMotionTrace(new StreamWriter(stream) { AutoFlush = true });
            var assembly = typeof(IdleMotionTrace).Assembly;
            trace.WriteHeader(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                assembly.ManifestModule.ModuleVersionId);
            return trace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Trace.TraceWarning("Idle motion trace unavailable: {0}", e.GetType().Name);
            return null;
        }
    }

    internal void WriteHeader(string? build, Guid binaryId) =>
        Write(new { Event = "session", Schema = 1, Build = build, BinaryId = binaryId, Utc = DateTimeOffset.UtcNow });

    internal void RecordDraw(IdleMotionDrawTrace draw)
    {
        if (_stopped) return;
        long id = ++_sequence;
        _pendingFrame = draw.Choice is null ? null : (id, draw.TickMs);
        Write(new { Event = "draw", Id = id, Draw = draw });
    }

    internal void RecordFrame(long tick, ReactionFrame frame)
    {
        if (_pendingFrame is not { } pending) return;
        // Only the rendering pass that made this draw can confirm its first frame.
        _pendingFrame = null;
        if (pending.Tick != tick) return;
        Write(new { Event = "frame", pending.Id, TickMs = tick, Pose = frame.Pose.ToString(),
            frame.Artwork, frame.ArtworkCell, frame.ElapsedMs, frame.DurationMs });
    }

    private void Write<T>(T entry)
    {
        if (_stopped) return;
        try
        {
            output.WriteLine(JsonSerializer.Serialize(entry, JsonOptions));
            if (++_written >= maxRecords) Dispose();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Idle motion trace stopped: {0}", e.GetType().Name);
            Dispose();
        }
    }

    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        _pendingFrame = null;
        try { output.Dispose(); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException) { }
    }
}
