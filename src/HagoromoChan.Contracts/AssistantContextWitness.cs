using System.Text.Json;
using System.Threading.Channels;

namespace HagoromoChan.Contracts;

// Historical correlation only. No snapshot, work counts, expression values,
// authorization token, message text, or task names can enter this storage.
public readonly record struct AssistantContextWitnessKey(Guid SessionId, Guid OperationId, long Generation)
{
    public bool IsValid => SessionId != Guid.Empty && OperationId != Guid.Empty && Generation > 0;
}
public enum AssistantContextWitnessStage { RelayAccepted, DesktopObserved, SelectionConsumed }
public enum AssistantContextWitnessWriter { Relay, Desktop }
public sealed record AssistantContextWitness(AssistantContextWitnessKey Key, AssistantContextWitnessStage Stage, DateTimeOffset AtUtc)
{
    public static void Emit(Action<AssistantContextWitness>? recorder, AssistantContextWitness item)
    {
        try { recorder?.Invoke(item); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or NotSupportedException) { /* The optional diagnostic must not change a live result. */ }
    }
}

// One file per writer and per existing profile directory. A record is not a
// live lease, never loaded by any selector or authorization boundary. Queue
// admission is nonblocking; all disk work happens away from the caller.
public sealed class AssistantContextWitnessJournal : IAsyncDisposable
{
    // A full day of ordinary 12/h observations (288) fits without replacing
    // a result every few minutes. No owner action has a transport deadline.
    public const int MaxOperations = 384, MaxFileBytes = 256 * 1024;
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    private readonly string path;
    private readonly AssistantContextWitnessWriter writer;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly Channel<AssistantContextWitness> queue = Channel.CreateBounded<AssistantContextWitness>(
        new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Task worker;

    public static string FileName(AssistantContextWitnessWriter writer) => writer switch
    {
        AssistantContextWitnessWriter.Relay => "assistant-context-relay-witness.json",
        AssistantContextWitnessWriter.Desktop => "assistant-context-desktop-witness.json",
        _ => throw new ArgumentOutOfRangeException(nameof(writer))
    };

    public AssistantContextWitnessJournal(string profileDirectory, AssistantContextWitnessWriter writer,
        Func<DateTimeOffset>? utcNow = null)
    {
        path = Path.Combine(Path.GetFullPath(profileDirectory), FileName(writer));
        this.writer = writer;
        this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        worker = Task.Run(ProcessAsync);
    }

    public void Record(AssistantContextWitness value)
    {
        if (Valid(value, writer)) queue.Writer.TryWrite(value);
    }

    private static bool Valid(AssistantContextWitness value, AssistantContextWitnessWriter writer) =>
        value.Key.IsValid && value.AtUtc.Offset == TimeSpan.Zero &&
        (writer == AssistantContextWitnessWriter.Relay
            ? value.Stage == AssistantContextWitnessStage.RelayAccepted
            : writer == AssistantContextWitnessWriter.Desktop &&
                value.Stage is AssistantContextWitnessStage.DesktopObserved or AssistantContextWitnessStage.SelectionConsumed);

    // Strict redacted file format: unknown, duplicate or malformed fields
    // are not historical evidence. An invalid previous file contributes no
    // records; a newly verified event can repair it without restoring state.
    private static bool Fields(JsonElement e, params string[] expected)
    {
        if (e.ValueKind != JsonValueKind.Object) return false;
        var names = e.EnumerateObject().Select(x => x.Name).ToArray();
        return names.Length == expected.Length && names.Distinct(StringComparer.Ordinal).Count() == names.Length &&
            expected.All(x => names.Contains(x, StringComparer.Ordinal));
    }

    private static bool Reparse(string file) =>
        File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0;

    public static IReadOnlyList<AssistantContextWitness> Read(string directory, AssistantContextWitnessWriter writer, DateTimeOffset nowUtc) =>
        ReadFile(Path.Combine(Path.GetFullPath(directory), FileName(writer)), writer, nowUtc);

    private static IReadOnlyList<AssistantContextWitness> ReadFile(string file, AssistantContextWitnessWriter writer, DateTimeOffset nowUtc)
    {
        try
        {
            if (nowUtc.Offset != TimeSpan.Zero || !File.Exists(file) || Reparse(file)) return [];
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxFileBytes) return [];
            byte[] data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
            if (stream.ReadByte() != -1) return [];
            using var json = JsonDocument.Parse(data);
            var root = json.RootElement;
            if (!Fields(root,"schemaVersion","writer","records") ||
                !root.GetProperty("schemaVersion").TryGetInt32(out int version) || version != 1 ||
                root.GetProperty("writer").GetString() != writer.ToString() ||
                root.GetProperty("records").ValueKind != JsonValueKind.Array) return [];
            var list = new List<AssistantContextWitness>();
            var seen = new HashSet<(AssistantContextWitnessKey, AssistantContextWitnessStage)>();
            foreach (var e in root.GetProperty("records").EnumerateArray())
            {
                if (list.Count >= MaxOperations * 2 || !Fields(e,"sessionId","operationId","generation","stage","atUtc") ||
                    !e.GetProperty("sessionId").TryGetGuid(out var session) ||
                    !e.GetProperty("operationId").TryGetGuid(out var operation) ||
                    !e.GetProperty("generation").TryGetInt64(out long generation) ||
                    !Enum.TryParse<AssistantContextWitnessStage>(e.GetProperty("stage").GetString(), out var stage) ||
                    e.GetProperty("stage").GetString() != stage.ToString() ||
                    !e.GetProperty("atUtc").TryGetDateTimeOffset(out var atUtc)) return [];
                var record = new AssistantContextWitness(new(session,operation,generation), stage, atUtc);
                if (!Valid(record,writer) || !seen.Add((record.Key,record.Stage))) return [];
                list.Add(record);
            }
            if (list.Select(x=>x.Key).Distinct().Count()>MaxOperations) return [];
            return Retained(list,nowUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or ArgumentException or FormatException or NotSupportedException) { return []; }
    }

    private static AssistantContextWitness[] Retained(IEnumerable<AssistantContextWitness> records, DateTimeOffset nowUtc) =>
        records.Where(x=>x.AtUtc <= nowUtc && nowUtc-x.AtUtc <= Retention)
            .GroupBy(x=>x.Key).OrderByDescending(g=>g.Max(x=>x.AtUtc)).Take(MaxOperations)
            .SelectMany(g=>g.OrderBy(x=>x.AtUtc).ThenBy(x=>x.Stage)).OrderBy(x=>x.AtUtc).ToArray();

    private async Task ProcessAsync()
    {
        // Retention maintenance is local, unrelated to context acquisition.
        // Nothing runs while the application is stopped; prune on restart
        // and once per hour even without new observations.
        SafePersist(null);
        while(true)
        {
            using var prune=new CancellationTokenSource(TimeSpan.FromHours(1));
            bool available;
            try { available=await queue.Reader.WaitToReadAsync(prune.Token).ConfigureAwait(false); }
            catch(OperationCanceledException) when (prune.IsCancellationRequested)
            { SafePersist(null); continue; }
            if(!available) break;
            while(queue.Reader.TryRead(out var item)) SafePersist(item);
        }
    }

    private void SafePersist(AssistantContextWitness? item)
    {
        try { Persist(item); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or ArgumentException or NotSupportedException) { /* Diagnostic loss, never a live failure. */ }
    }

    private void Persist(AssistantContextWitness? item)
    {
        var now=utcNow();
        if (now.Offset != TimeSpan.Zero || (item is not null && (item.AtUtc>now || now-item.AtUtc>Retention)) ||
            (item is null && !File.Exists(path))) return;
        string lockPath=path+".lock";
        // Separate process writers have separate files; refuse a conflicting
        // same-writer process rather than block any UI or reuse another file.
        if (Reparse(lockPath) || Reparse(path)) return;
        using var hold=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        // A crash can leave our redacted create-new temp. Prune only our
        // exact name pattern, never unrelated files or a newly active temp.
        var prefix=Path.GetFileName(path)+".";
        foreach(var old in Directory.EnumerateFiles(Path.GetDirectoryName(path)!,prefix+"*.tmp"))
        {
            try
            {
                var name=Path.GetFileName(old);
                if(name.StartsWith(prefix,StringComparison.Ordinal) && name.EndsWith(".tmp",StringComparison.Ordinal) &&
                    Guid.TryParseExact(name[prefix.Length..^4],"N",out _) && !Reparse(old) &&
                    now-File.GetLastWriteTimeUtc(old)>Retention) File.Delete(old);
            }
            catch(Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        var records=ReadFile(path,writer,now);
        if (item is not null && records.Any(x=>x.Key==item.Key&&x.Stage==item.Stage)) return;
        var retained=Retained(item is null ? records : records.Append(item),now);
        var data=JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion=1,writer=writer.ToString(),
            records=retained.Select(x=>new { sessionId=x.Key.SessionId,operationId=x.Key.OperationId,
                generation=x.Key.Generation,stage=x.Stage.ToString(),atUtc=x.AtUtc })
        });
        if (data.Length>MaxFileBytes) return;
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                output.Write(data);output.Flush(flushToDisk:true);
            }
            File.Move(temp,path,true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        await worker.ConfigureAwait(false);
    }
}
