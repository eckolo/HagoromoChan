namespace HagoromoChan.Desktop;

// One logical motion, six immutable authored atlases. No dynamic prop transform.
internal static class WorkActivityCells
{
    public const string Artwork = "work-activity";
    internal enum Cell
    {
        Idle, ReachStart, ReachSleeve, Extract, LiftScroll, ClosedScroll, HalfOpen, OpenScroll,
        ReadDown, GazeLeft, GazeRight, GazeUp, Blink,
        ReleaseStart, ReleaseExtend, Point, ThinkEntry, ThinkApex, ThinkReturn,
        BrushReach, BrushLift, BrushReady, BrushTouch, BrushStroke,
        SpellHand, SpellForm, SpellHold, SpellDisperse,
        CenterScroll, GlanceLeftBridge, GlanceRightBridge, SpellRaiseBridge
    }
    internal readonly record struct Atlas(string File, Cell First, int Count);
    public static IReadOnlyList<Atlas> Atlases { get; } = Array.AsReadOnly(new Atlas[]
    {
        new("takeout", Cell.ReachStart, 7), new("reading", Cell.ReadDown, 5),
        new("onehand", Cell.ReleaseStart, 6), new("writing", Cell.BrushReach, 5),
        new("magic", Cell.SpellHand, 4), new("bridges", Cell.CenterScroll, 4)
    });
    public const int Count = 32;
    // Time for the intentional pose, not an across-the-board speed factor.
    // The reading bridges are quick eye-led transitions; it is the destination
    // that needs time to read. Likewise, let the raised hand prepare, the spell
    // form, settle and dissipate before recovering the hand. Do not stretch
    // ordinary writing, storage or blink, or move the live 7 s variation clock.
    private static readonly int[] Exposure =
    [
        1,105,115,140,130,140,140,160, // takeout / storage
        1000,640,640,560,120,        // reading / gaze / blink
        120,120,600,120,520,140,     // point / think
        120,130,180,140,180,         // writing
        210,300,1050,280,            // spell hand / form / hold / disperse
        90,120,120,150               // center / eye-led bridges / spell raise
    ];

    public static int Duration(Cell cell) => Exposure[(int)cell];
    public static bool CanYield(Cell c) => c is Cell.Idle or Cell.OpenScroll or Cell.ReadDown or Cell.GazeLeft or
        Cell.GazeRight or Cell.GazeUp or Cell.Point or Cell.ThinkApex or Cell.ReleaseStart or Cell.BrushReady or Cell.SpellHold;

    private static ReactionTimeline.Part Part(Cell cell) => new(Duration(cell), CanYield(cell), 0, 0, (int)cell);
    private static readonly ReactionTimeline[] LivePhases = Enum.GetValues<Cell>()
        .Select(cell => new ReactionTimeline(false, Part(cell))).ToArray();
    public static ReactionTimeline LivePhase(Cell cell) => LivePhases[(int)cell];

    private static readonly Cell[] Takeout =
        [Cell.Idle, Cell.ReachStart, Cell.ReachSleeve, Cell.Extract, Cell.LiftScroll, Cell.CenterScroll, Cell.ClosedScroll, Cell.HalfOpen, Cell.OpenScroll, Cell.ReadDown];
    private static readonly Cell[][] Chains =
    [
        Takeout, Takeout.Reverse().ToArray(),
        [Cell.OpenScroll, Cell.ReleaseStart, Cell.ReleaseExtend, Cell.Point],
        [Cell.Point, Cell.ReleaseExtend, Cell.ReleaseStart, Cell.OpenScroll], [Cell.ReleaseExtend, Cell.ReleaseStart],
        [Cell.ReadDown, Cell.GlanceLeftBridge, Cell.GazeLeft, Cell.GlanceLeftBridge, Cell.ReadDown, Cell.GlanceRightBridge, Cell.GazeRight, Cell.GlanceRightBridge, Cell.ReadDown, Cell.Blink, Cell.ReadDown],
        [Cell.OpenScroll, Cell.GazeUp, Cell.OpenScroll],
        [Cell.ReleaseStart, Cell.ThinkEntry, Cell.ThinkApex, Cell.ThinkReturn, Cell.ReleaseStart],
        [Cell.ReleaseStart, Cell.BrushReach, Cell.BrushLift, Cell.BrushReady, Cell.BrushTouch, Cell.BrushStroke, Cell.BrushReady],
        [Cell.BrushReady, Cell.BrushLift, Cell.BrushReach, Cell.ReleaseStart],
        [Cell.ReleaseStart, Cell.SpellRaiseBridge, Cell.SpellHand, Cell.SpellForm, Cell.SpellHold, Cell.SpellDisperse, Cell.SpellHand, Cell.SpellRaiseBridge, Cell.ReleaseStart]
    ];
    // SpellHand is reused by entry & exit. Formation / contact are directed.
    private static readonly Dictionary<Cell, Cell[]> Links = Chains.SelectMany(c => c.Zip(c.Skip(1)))
        .GroupBy(p => p.First).ToDictionary(g => g.Key, g => g.Select(p => p.Second).Distinct().ToArray());

    public static IReadOnlyList<Cell> Path(Cell from, Cell to)
    {
        if (from == to) return [];
        var queue = new Queue<Cell>();
        var visited = new Dictionary<Cell, Cell> { [from] = from };
        queue.Enqueue(from);
        while (queue.TryDequeue(out var current))
        {
            if (!Links.TryGetValue(current, out var edges)) continue;
            foreach (var next in edges)
            {
                if (!visited.TryAdd(next, current)) continue;
                if (next == to)
                {
                    var path = new List<Cell>();
                    for (var cursor = to; cursor != from; cursor = visited[cursor]) path.Add(cursor);
                    path.Reverse();
                    return path;
                }
                queue.Enqueue(next);
            }
        }
        throw new InvalidOperationException("No authored prop transition.");
    }

    public static ReactionTimeline Preview(params Cell[] targets)
    {
        var prior = Cell.Idle;
        var parts = new List<ReactionTimeline.Part>();
        foreach (var target in targets.Append(Cell.Idle))
        {
            foreach (var step in Path(prior, target))
                parts.Add(step == Cell.Idle ? new(120, true, 0, 0, ShowResting: true) :
                    Part(step));
            prior = target;
        }
        return new(false, parts.ToArray());
    }
    public static ReactionTimeline ResearchPreview() =>
        Preview(Cell.ReadDown, Cell.GazeLeft, Cell.ReadDown, Cell.Blink, Cell.ReadDown, Cell.GazeRight,
            Cell.ReadDown, Cell.OpenScroll, Cell.GazeUp, Cell.ReadDown, Cell.Point, Cell.ReadDown);
    public static ReactionTimeline TransitionPreview() =>
        Preview(Cell.ReadDown, Cell.BrushStroke, Cell.ReadDown, Cell.SpellHold, Cell.ReadDown,
            Cell.BrushStroke, Cell.SpellHold, Cell.BrushStroke, Cell.ThinkApex, Cell.ReadDown, Cell.OpenScroll, Cell.GazeUp, Cell.ReadDown);
}

// Only confirmed reader processing is live. Writing and magic are available
// to the shared path/preview renderer but are never inferred from remote work.
internal sealed class WorkActivityPlayback
{
    private WorkActivityCells.Cell _cell = WorkActivityCells.Cell.Idle;
    private long _at, _until, _nextVariation;
    private int _variation;
    private bool _stopping;
    private WorkActivityCells.Cell? _target;
    public bool Active => _cell != WorkActivityCells.Cell.Idle;
    public void Start(long now)
    {
        if (Active) return;
        _stopping = false; _variation = 0;
        _target = WorkActivityCells.Cell.ReadDown;
        _nextVariation = now + 7000;
        Step(WorkActivityCells.Cell.ReachStart, now);
    }
    public void Cancel()
    {
        _cell = WorkActivityCells.Cell.Idle; _stopping = false; _target = null;
    }
    public void ResumeAfterHold(long elapsed)
    {
        if (!Active) return;
        _at += elapsed; _until += elapsed; _nextVariation += elapsed;
    }
    private void Step(WorkActivityCells.Cell cell, long now)
    {
        _cell = cell; _at = now; _until = now + WorkActivityCells.Duration(cell);
    }
    public void Advance(long now, bool eligible, bool priority)
    {
        if (!Active) return;
        var justStopping = !_stopping && (!eligible || priority);
        if (justStopping) _stopping = true;
        if (now < _at || now - _until > 3000) { Cancel(); return; }
        if (now < _until && !(justStopping && WorkActivityCells.LivePhase(_cell).CanYieldAt(now - _at))) return;
        if (_stopping) { Step(WorkActivityCells.Path(_cell, WorkActivityCells.Cell.Idle)[0], now); return; }
        if (_target is { } target && _cell != target) { Step(WorkActivityCells.Path(_cell, target)[0], now); return; }
        if (_target == _cell && _cell != WorkActivityCells.Cell.ReadDown)
        {
            _target = WorkActivityCells.Cell.ReadDown;
            Step(WorkActivityCells.Path(_cell, _target.Value)[0], now); return;
        }
        if (now >= _nextVariation)
        {
            _target = (_variation++ % 4) switch
            {
                0 => WorkActivityCells.Cell.GazeLeft, 1 => WorkActivityCells.Cell.Blink,
                2 => WorkActivityCells.Cell.GazeRight, _ => WorkActivityCells.Cell.Point
            };
            _nextVariation = now + 7000;
            Step(WorkActivityCells.Path(_cell, _target.Value)[0], now);
        }
        else Step(WorkActivityCells.Cell.ReadDown, now);
    }
    public ReactionFrame Frame(long now)
    {
        var phase = WorkActivityCells.LivePhase(_cell);
        var elapsed = Math.Clamp(now - _at, 0, phase.Duration - 1);
        return new(ReactionPose.WorkActivity, phase.PhaseTime(elapsed), phase.Duration,
            Artwork: WorkActivityCells.Artwork, ArtworkCell: phase.Cell(elapsed), PreferredIntervalMs: 30);
    }
}
