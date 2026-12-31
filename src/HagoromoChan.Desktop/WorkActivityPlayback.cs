using Cell = HagoromoChan.Desktop.WorkActivityCells.Cell;
using Atlas = HagoromoChan.Desktop.WorkActivityCells.Atlas;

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
    public const int Count = 32;
    internal static WorkMotionGraph Graph { get; }=new();
    public static IReadOnlyList<Atlas> Atlases => Graph.Atlases;
    public static int Duration(Cell cell) => Graph.Duration(cell);
    public static bool CanYield(Cell cell) => Graph.CanYield(cell);
    public static ReactionTimeline LivePhase(Cell cell) => Graph.LivePhase(cell);
    public static IReadOnlyList<Cell> Path(Cell from,Cell to) => Graph.Path(from,to);
    public static ReactionTimeline Preview(params Cell[] targets) => Graph.Preview(targets);
    public static ReactionTimeline ResearchPreview() => MotionCatalog.Resolve(new(MotionId.Reader)).Timeline;
    public static ReactionTimeline TransitionPreview() => MotionCatalog.Resolve(new(MotionId.WorkTransitions)).Timeline;
}

// Data owned by the motion catalog through its typed graph reference.
// Directed edge order is authored, including stable shortest-path tie-break.
internal sealed class WorkMotionGraph
{
    public IReadOnlyList<Atlas> Atlases { get; } = Array.AsReadOnly(new Atlas[]
    {
        new("takeout", Cell.ReachStart, 7), new("reading", Cell.ReadDown, 5),
        new("onehand", Cell.ReleaseStart, 6), new("writing", Cell.BrushReach, 5),
        new("magic", Cell.SpellHand, 4), new("bridges", Cell.CenterScroll, 4)
    });

    // Time for the intentional pose, not an across-the-board speed factor.
    // The reading bridges are quick eye-led transitions; it is the destination
    // that needs time to read. Likewise, let the raised hand prepare, the spell
    // form, settle and dissipate before recovering the hand. Do not stretch
    // ordinary writing, storage or blink, or move the live 7 s variation clock.
    private readonly int[] Exposure =
    [
        1,105,115,140,130,140,140,160, // takeout / storage
        1000,640,640,560,120,        // reading / gaze / blink
        120,120,600,120,520,140,     // point / think
        120,130,180,140,180,         // writing
        210,300,1050,280,            // spell hand / form / hold / disperse
        90,120,120,150               // center / eye-led bridges / spell raise
    ];

    public int Duration(Cell cell) => Exposure[(int)cell];
    public bool CanYield(Cell c) => c is Cell.Idle or Cell.OpenScroll or Cell.ReadDown or Cell.GazeLeft or
        Cell.GazeRight or Cell.GazeUp or Cell.Point or Cell.ThinkApex or Cell.ReleaseStart or Cell.BrushReady or Cell.SpellHold;

    private ReactionTimeline.Part Part(Cell cell) => new(Duration(cell), CanYield(cell), 0, 0, (int)cell);
    private readonly ReactionTimeline[] LivePhases;
    public ReactionTimeline LivePhase(Cell cell) => LivePhases[(int)cell];

    private readonly Cell[] Takeout =
        [Cell.Idle, Cell.ReachStart, Cell.ReachSleeve, Cell.Extract, Cell.LiftScroll, Cell.CenterScroll, Cell.ClosedScroll, Cell.HalfOpen, Cell.OpenScroll, Cell.ReadDown];
        private static Cell[][] AuthoredChains(Cell[] Takeout) =>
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
    private readonly Dictionary<Cell, Cell[]> Links;
    public WorkMotionGraph()
    {
        LivePhases=Enum.GetValues<Cell>().Select(cell=>new ReactionTimeline(false,Part(cell))).ToArray();
        Links=AuthoredChains(Takeout).SelectMany(c=>c.Zip(c.Skip(1)))
            .GroupBy(p=>p.First).ToDictionary(g=>g.Key,g=>g.Select(p=>p.Second).Distinct().ToArray());
    }
    public IReadOnlyList<Cell> Edges(Cell from) => Links.TryGetValue(from,out var edges)
        ? Array.AsReadOnly(edges) : Array.Empty<Cell>();

    public IReadOnlyList<Cell> Path(Cell from, Cell to)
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

    public ReactionTimeline Preview(params Cell[] targets)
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
    public ReactionTimeline ResearchPreview() =>
        Preview(Cell.ReadDown, Cell.GazeLeft, Cell.ReadDown, Cell.Blink, Cell.ReadDown, Cell.GazeRight,
            Cell.ReadDown, Cell.OpenScroll, Cell.GazeUp, Cell.ReadDown, Cell.Point, Cell.ReadDown);
    public ReactionTimeline TransitionPreview() =>
        Preview(Cell.ReadDown, Cell.BrushStroke, Cell.ReadDown, Cell.SpellHold, Cell.ReadDown,
            Cell.BrushStroke, Cell.SpellHold, Cell.BrushStroke, Cell.ThinkApex, Cell.ReadDown, Cell.OpenScroll, Cell.GazeUp, Cell.ReadDown);
}

// Only confirmed reader processing is live. Writing and magic are available
// to the shared path/preview renderer but are never inferred from remote work.
internal sealed class WorkActivityPlayback
{
    private MotionRef? _motion;
    private MotionTriggerId? _trigger;
    private string? _sourceOperation;
    private WorkMotionGraph? _graph;
    private ReaderPlaybackPolicy? _policy;
    private int? _interval;
    private string? _artwork;
    internal MotionRef? ActiveMotion => Active ? _motion : null;
    internal MotionTriggerId? ActiveTrigger => Active ? _trigger : null;
    internal string? ActiveSource => Active ? _sourceOperation : null;
    private WorkActivityCells.Cell _cell = WorkActivityCells.Cell.Idle;
    private long _at, _until, _nextVariation;
    private int _variation;
    private bool _stopping;
    private WorkActivityCells.Cell? _target;
    public bool Active => _cell != WorkActivityCells.Cell.Idle;
    public void Start(MotionTriggerId triggerId,string operation,long now)
    {
        if (Active) return;
        var trigger=MotionTriggerCatalog.Resolve(triggerId);
        var data=MotionCatalog.Resolve(trigger.Motion);
        _policy=trigger.Reader ?? throw new InvalidOperationException("Only a verified Reader trigger can start a graph.");
        _graph=data.WorkGraph ?? throw new InvalidOperationException("Reader motion requires an authored graph.");
        _motion=trigger.Motion;_trigger=triggerId;_sourceOperation=operation;
        _interval=data.PreferredIntervalMs;_artwork=data.Artwork;
        _stopping = false; _variation = 0;
        _target = _policy!.ReadTarget;
        _nextVariation = now + _policy!.VariationMs;
        Step(_policy!.Entry, now);
    }
    public void Cancel()
    {
        _cell = WorkActivityCells.Cell.Idle; _stopping = false; _target = null;
        _motion=null;_trigger=null;_sourceOperation=null;_graph=null;_policy=null;_interval=null;_artwork=null;
    }
    public void ResumeAfterHold(long elapsed)
    {
        if (!Active) return;
        _at += elapsed; _until += elapsed; _nextVariation += elapsed;
    }
    private void Step(WorkActivityCells.Cell cell, long now)
    {
        _cell = cell; _at = now; _until = now + _graph!.Duration(cell);
    }
    public void Advance(long now, bool eligible, bool priority)
    {
        if (!Active) return;
        var justStopping = !_stopping && (!eligible || priority);
        if (justStopping) _stopping = true;
        if (now < _at || now - _until > _policy!.MaxLateMs) { Cancel(); return; }
        if (now < _until && !(justStopping && _graph!.LivePhase(_cell).CanYieldAt(now - _at))) return;
        if (_stopping) { Step(Next(_policy!.Exit), now); if(!Active) Cancel(); return; }
        if (_target is { } target && _cell != target) { Step(Next(target), now); return; }
        if (_target == _cell && _cell != _policy!.ReadTarget)
        {
            _target = _policy!.ReadTarget;
            Step(Next(_target.Value), now); return;
        }
        if (now >= _nextVariation)
        {
            _target = _policy!.Variations[_variation++ % _policy.Variations.Count];
            _nextVariation = now + _policy!.VariationMs;
            Step(Next(_target.Value), now);
        }
        else Step(_policy!.ReadTarget, now);
    }
    private Cell Next(Cell target)
    {
        var path=_graph!.Path(_cell,target);
        if(path.Any(c=>!_policy!.Allows(c)))
            throw new InvalidOperationException("Reader live path cannot traverse inspection-only cells.");
        return path[0];
    }
    public ReactionFrame Frame(long now)
    {
        var phase = _graph!.LivePhase(_cell);
        var elapsed = Math.Clamp(now - _at, 0, phase.Duration - 1);
        return new(ReactionPose.WorkActivity, phase.PhaseTime(elapsed), phase.Duration,
            Artwork: _artwork!, ArtworkCell: phase.Cell(elapsed), PreferredIntervalMs: _interval);
    }
}
