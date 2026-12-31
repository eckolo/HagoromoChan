using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

internal enum ReactionPose { Still, Idle, Unread, Thinking, Look, Farewell, Wave, Review, Failed, Jump, Shutdown, StartupBow, MenuPeek, ConversationOpen, ConversationClose, EyeBlink, EyeGlance, EyeBlinkDouble, Breeze, Confusion, WorkActivity }

internal readonly record struct ReactionFrame(ReactionPose Pose, long ElapsedMs, int DurationMs,
    double GazeX = 0, double GazeY = 0, bool AllowsGaze = false, double ArtworkProgress = 0,
    bool DirectGaze = false, string Artwork = "frozen", bool LooksAtUnread = false,
    int ArtworkCell = -1, int? PreferredIntervalMs = null, bool RequiresPresentationCommit = false)
{
    public int SamplingIntervalMs => PreferredIntervalMs ?? (AllowsGaze ? 100 : 50);
}

// A causal observation may need a sample before a Background dispatcher
// timer gets a turn. This fence shares the normal sampling path, bounds
// additional work to one pending request, and prevents a stale wake after
// a normal render already serviced the latest state.
internal sealed class ReactionFrameWake
{
    internal const long MinimumIntervalMs = 30;
    private long? _lastSample;
    private bool _pending;

    internal void NoteSample(long now) => _lastSample = now;

    private bool Ready(long now, bool needed) =>
        needed && (_lastSample is not long last || now - last >= MinimumIntervalMs);

    internal bool TryQueue(long now, bool needed)
    {
        if (_pending || !Ready(now, needed)) return false;
        _pending = true;
        return true;
    }

    internal bool TryTake(long now, bool needed)
    {
        if (!_pending) return false;
        _pending = false;
        return Ready(now, needed);
    }
}

// Local actions select complete individually drawn cells, never transforms of
// the standing artwork. Durations also drive the shared playback boundaries.
internal static class LocalMotionCells
{
    public const int Width = 288, Height = 368, Count = 3, FootX = 144, FootY = 360;
    public const string Startup = "startup-bow", PeekLeft = "peek-left", PeekRight = "peek-right",
        TiltLeft = "head-tilt-left", TiltRight = "head-tilt-right", Close = "conversation-close";
    public const string Failed = "failed";
    public const string DirectionalLook = "look-continuity";
    public const string Jump = "jumping";
    public const string GlanceLeft = "idle-glance-left", GlanceRight = "idle-glance-right", Breeze = "idle-breeze", Confusion = "context-confusion", Wave = "waving";
    public static IReadOnlyList<string> Keys { get; } = Array.AsReadOnly(new[] {
        Startup, PeekLeft, PeekRight, TiltLeft, TiltRight, Close, GlanceLeft, GlanceRight, Breeze, Confusion, Wave, Jump, DirectionalLook, Failed
    });
    // Existing custom packs can continue providing cells under the old keys.
    public static IReadOnlyDictionary<string, string> LegacyPackKeys { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PeekLeft] = "menu-peek-left", [PeekRight] = "menu-peek-right", [TiltLeft] = "conversation-open"
        };
    public static bool Contains(string key) => Keys.Contains(key, StringComparer.Ordinal);
    // Logical local keys include the old custom pack close action, but
    // standard artwork has one canonical bow sheet and no close duplicate.
    public static string StandardKeyFor(string key) => key == Close ? Startup : key;
    public static IReadOnlyList<string> StandardKeys { get; } = Array.AsReadOnly(Keys.Select(StandardKeyFor).Distinct(StringComparer.Ordinal).ToArray());
    // Existing/custom local sheets retain the default three cells. Standard
    // artwork can independently provide additional individually drawn poses.
    public static int CountFor(string key) => StandardKeyFor(key) switch { Startup or Confusion => 6, PeekLeft or PeekRight => 5, Wave or Jump => 8, DirectionalLook => 13, Failed => 10, _ => Count };
    // A standard-only indexed conversion of a historical progress-based
    // action must not change that key's existing custom-pack playback mode.
    public static bool UsesLegacyPackProgress(string key) => key is Wave or Jump or Failed;
    // An airborne pose may rise above the original art's hair margin.
    // Extra transparent upper room preserves the width, scale and sole baseline.
    public static int TopPaddingFor(string key) => key == Jump ? 40 : 0;
    public static int HeightFor(string key) => Height + TopPaddingFor(key);
    public static int FootYFor(string key) => FootY + TopPaddingFor(key);
}

// ReadMessagesAsync passes the sequence-ordered desktop history after its last page succeeds.
// History may already contain rows from an earlier, incomplete read or a POST beyond the cursor.
internal sealed class ReactionInbox
{
    private readonly HashSet<string> _seenAssistantIds = new(StringComparer.Ordinal);
    private long? _cursor;
    private string? _cursorId;

    public IReadOnlyList<ChatMessage> ObserveCompletedRead(IReadOnlyList<ChatMessage> snapshot, long cursor)
    {
        var end = CountThrough(snapshot, cursor);
        if (cursor < 0 || (cursor > 0 && (end == 0 || snapshot[end - 1].Sequence != cursor)))
        {
            _cursor = null;
            return Array.Empty<ChatMessage>();
        }

        var prior = _cursor.GetValueOrDefault();
        var start = CountThrough(snapshot, prior);
        var continuous = _cursor.HasValue && prior <= cursor && (prior == 0 ||
            (start > 0 && snapshot[start - 1].Sequence == prior && snapshot[start - 1].Id == _cursorId));
        if (!continuous)
        {
            _seenAssistantIds.Clear();
            start = 0;
        }

        List<ChatMessage>? fresh = null;
        for (var index = start; index < end; index++)
        {
            var row = snapshot[index];
            if (row.Role == "assistant" && _seenAssistantIds.Add(row.Id) && continuous)
                (fresh ??= []).Add(row);
        }

        _cursor = cursor;
        _cursorId = end > 0 ? snapshot[end - 1].Id : null;
        return fresh is null ? Array.Empty<ChatMessage>() : fresh;
    }

    private static int CountThrough(IReadOnlyList<ChatMessage> snapshot, long sequence)
    {
        var lo = 0;
        var hi = snapshot.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (snapshot[mid].Sequence <= sequence)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }
}

// Phase boundaries, not pose-specific interruption branches, govern all
// playback. Artwork may stretch/compress within each part without changing
// the monotonic timeout or the scheduler's designated rest boundaries.
internal sealed class ReactionTimeline
{
    internal readonly record struct Part(int Ms, bool CanYield, double From, double To, int Cell = -1, bool ShowResting = false);
    private readonly bool repeat;
    private readonly Part[] parts;
    public int Duration { get; }

    public ReactionTimeline(bool repeat, params Part[] parts)
    {
        if (parts.Length == 0 || parts.Any(part => part.Ms <= 0 ||
            !double.IsFinite(part.From) || !double.IsFinite(part.To) ||
            part.From is < 0 or > 1 || part.To is < 0 or > 1))
            throw new ArgumentException("A motion needs nonempty, positive, normalized phases.", nameof(parts));
        if (repeat && !parts.Any(part => part.CanYield))
            throw new ArgumentException("A repeating motion must offer a switch boundary.", nameof(parts));
        this.repeat = repeat;
        this.parts = (Part[])parts.Clone();
        Duration = this.parts.Sum(part => part.Ms);
    }

    // The event may append a neutral handoff interval without declaring
    // the authored motion a second time. Preview still uses the base object.
    public ReactionTimeline WithRest(int ms) => ms == 0 ? this :
        !repeat && ms > 0 ? new(false, [.. parts, new(ms, true, 0, 0, ShowResting: true)]) :
        throw new ArgumentException("A trailing rest requires a finite motion and positive duration.", nameof(ms));

    public bool CanYieldAt(long elapsed) =>
        (!repeat && elapsed >= Duration) || Locate(elapsed).Part.CanYield;

    private (Part Part, long Position, long End) Locate(long elapsed)
    {
        var bounded = Math.Max(0, elapsed);
        var at = repeat ? bounded % Duration : Math.Min(bounded, Duration - 1);
        long start = 0;
        foreach (var part in parts)
        {
            var end = start + part.Ms;
            if (at < end)
                return (part, at - start, bounded >= Duration && !repeat ? long.MaxValue : bounded + end - at);
            start = end;
        }
        throw new InvalidOperationException("Reaction timeline has no active phase.");
    }

    public long PhaseTime(long elapsed) => repeat ? elapsed % Duration : Math.Min(elapsed, Duration);

    public bool ShowsResting(long elapsed) => Locate(elapsed).Part.ShowResting;

    public int Cell(long elapsed) => !repeat && elapsed >= Duration ? -1 : Locate(elapsed).Part.Cell;

    public double Progress(long elapsed)
    {
        if (!repeat && elapsed >= Duration)
            return parts[^1].To;
        var (part, position, _) = Locate(elapsed);
        return part.From + (part.To - part.From) * position / part.Ms;
    }

    // A delayed render can cross a valid hand-off boundary and land inside the
    // next protected phase. Do not require a tick to hit the exact boundary.
    public bool CanYieldBetween(long from, long to)
    {
        if (to < from) return false;
        if (!repeat && to >= Duration) return true;
        if (repeat && to - from >= Duration) return true;
        for (var time = from; time <= to;)
        {
            var (part, _, end) = Locate(time);
            if (part.CanYield) return true;
            if (end <= time || end > to) return false;
            time = end;
        }
        return false;
    }
}

// Directional art is a neutral cell plus three independently drawn stages
// (eye lead, intermediate head, apex) for left/right/up/down. The controller
// owns the latest demand and last shown pose, not a queue of directions.
internal sealed class LookArtContinuation
{
    internal const int InitialStepMs = 60, RetargetStepMs = 45;
    private int _cell, _target;
    private bool _active, _initial;
    private long _lastStep;
    public int Cell => _cell;
    public bool Active => _active;
    public void Reset() { _active = _initial = false; _cell = _target = 0; _lastStep = 0; }
    public void Pause(long duration) { if (_active) _lastStep += Math.Max(0, duration); }

    // Same neutral threshold and diagonal hysteresis as the original
    // bundled look selector, now applied to the newest direction demand.
    internal static int Direction(double x, double y, int previous = 0)
    {
        var dx = Math.Abs(x); var dy = Math.Abs(y);
        if (Math.Max(dx, dy) < .18) return 0;
        bool horizontal = Math.Abs(dx-dy) < .13 && previous != 0
            ? previous is 1 or 2 : dx >= dy;
        return horizontal ? (x < 0 ? 1 : 2) : (y < 0 ? 3 : 4);
    }
    private static int Apex(int direction) => direction * 3;
    private static int CellDirection(int cell) => cell == 0 ? 0 : (cell-1)/3+1;
    private int Step()
    {
        if (_cell == Apex(_target)) return _cell;
        if (_cell == 0) return _target == 0 ? 0 : Apex(_target)-2;
        if (CellDirection(_cell) == _target) return _cell+1;
        return (_cell-1)%3 == 0 ? 0 : _cell-1;
    }

    internal int Observe(double x, double y, long now, long elapsed)
    {
        var target = Direction(x,y,_target);
        if (!_active)
        {
            _active = _initial = true;
            _target = target;
            _lastStep = now - Math.Min(Math.Max(0,elapsed),180);
        }
        if (target != _target)
        {
            // Re-route immediately from the actual last displayed cell. A
            // burst cannot reset a countdown and never completes stale targets.
            _target = target; _initial = false;
            if (now - _lastStep >= RetargetStepMs && _cell != Apex(_target))
            { _cell = Step(); _lastStep = now; }
            return _cell;
        }
        int interval = _initial ? InitialStepMs : RetargetStepMs;
        while (now - _lastStep >= interval && _cell != Apex(_target))
        {
            _cell = Step(); _lastStep += interval;
        }
        if (_cell == Apex(_target)) _initial = false;
        return _cell;
    }

    // One-shot player uses the same authored sequence, with a short hold
    // and visible return. Its pedagogic hold does not change live selection.
    internal static ReactionTimeline Preview(double x,double y)
    {
        int apex = Apex(Direction(x,y));
        if (apex == 0) throw new ArgumentException("Directional preview needs a target.");
        return new(false,new(60,false,0,0,0),new(60,false,0,0,apex-2),
            new(60,false,0,0,apex-1),new(240,false,0,0,apex),
            new(60,false,0,0,apex-1),new(60,false,0,0,apex-2),new(60,false,0,0,0));
    }
}

// All times come from the same monotonic UI clock. Input/data bookkeeping
// never wait on an animation deadline.
internal sealed class CharacterReactionState(bool customArtwork = false,
    Func<int, int, int>? nextRandom = null, Func<string, bool>? idleArtworkAvailable = null,
    IContextualInference? contextualInference = null,
    int contextualInferenceBudgetMs = ContextualInferenceBoundary.DefaultBudgetMs,
    bool automaticConfusionEnabled = true)
{
    // Verification-only pause of the two automatic M33 causes. Keep the
    // shared selector and explicit confusion preview available for review.
    internal const bool DesktopAutomaticConfusionEnabled = false;
    private const int QueueLifetimeMs = 3000;
    private const int MaxPending = 4;
    private const int HoldLimitMs = 1000;
    private const int GazeIntroMs = 180;
    private const int ReviewReturnMs = 620;
    private const int PanelInputGraceMs = 350;
    private const int WindowGazeHoldMs = 1600;
    private const int WaitingCycleMs = 6000;
    private const int WaitingRestMs = 1400;
    private const int WaitingEnterMs = 200, WaitingHoldMs = 550, WaitingReturnMs = 250;
    private const int WaitingMotionMs = WaitingEnterMs + WaitingHoldMs + WaitingReturnMs;
    private const int CustomWaitingMotionMs = 700;
    internal const int UnreadCycleMs = 7000;
    private const int UnreadFrontMs = 6000;
    internal const string EyeBlinkArtwork = "eye-blink", UnreadBlinkArtwork = "unread-blink";
    private const double UnreadGlanceStart = (double)UnreadFrontMs / UnreadCycleMs;
    private const int ClosingWaitMs = 800;
    internal const int ClosingDeadlineMs = 1600;

    private enum Aim { None, Wait, Cursor }
    private enum Suspension { None, Hold, Drag }
    private sealed record PreviewBinding(string Key, string JapaneseName, string Purpose,
        bool FaceLeft = false, int StartMs = 0, int? LengthMs = null, double X = 0, double Y = 0);
    // Motion data (the reusable drawing and timing recipe) is a separate
    // registry from event activation, which owns visibility, priority,
    // queue, rest and interruption rules. Bow is the first migrated entry;
    // the remaining legacy inline recipes keep existing behavior.
    private enum MotionId { Bow, CustomStartupBow, CustomCloseBow }
    private sealed record MotionData(string Artwork, ReactionTimeline Timeline, int? PreferredIntervalMs);
    private sealed record MotionDefinition(ReactionPose Pose, string? InlineArtwork = null, ReactionTimeline? InlineTimeline = null,
        ReactionTimeline? CustomTimeline = null, Aim Aim = Aim.None, bool? Visible = null,
        bool Coalesce = false, string? DirectArtwork = null, double? UnreadLookFrom = null,
        bool WhileMenuOpen = false, string? LeftArtwork = null, int? ShutdownPlaybackLimitMs = null,
        PreviewBinding[]? Preview = null, ReactionPose? PreviewAlias = null, bool RestingOnStandard = false, int? PreferredIntervalMs = null,
        ContextualReactionKind? Context = null, MotionId? DataId = null, MotionId? CustomDataId = null, int RestAfterMs = 0, string? StandardArtwork = null)
    {
        private MotionData? SharedData => DataId is MotionId id
            ? InlineArtwork is null && InlineTimeline is null && PreferredIntervalMs is null
                ? MotionDataRegistry[id] : throw new InvalidOperationException("Referenced motion data cannot also supply inline artwork, timing or cadence.")
            : null;
        public string Artwork => SharedData?.Artwork ?? InlineArtwork ?? throw new InvalidOperationException("Motion artwork is not defined.");
        public ReactionTimeline Timeline => SharedData?.Timeline ?? InlineTimeline ?? throw new InvalidOperationException("Motion timeline is not defined.");
        public MotionData? CustomData => CustomDataId is MotionId id
            ? CustomTimeline is null ? MotionDataRegistry[id] : throw new InvalidOperationException("Referenced custom motion data cannot also supply an inline timeline.")
            : null;
        public int? SamplingInterval(bool custom) => (custom ? CustomData?.PreferredIntervalMs : null) ?? SharedData?.PreferredIntervalMs ?? PreferredIntervalMs;
    }
    private readonly record struct Queued(MotionDefinition Definition, long At, bool FaceLeft,
        bool SkipUnstartedConversationGreeting = false);
    private readonly record struct Playing(MotionDefinition Definition, ReactionTimeline Timeline, long Started, string Artwork, long? EligibleAfter = null)
    {
        public ReactionPose Pose => Definition.Pose;
        public long Elapsed(long now) => Math.Max(0, now - Started);
        public bool InProtectedPhase(long now) => !Timeline.CanYieldAt(Elapsed(now));
        public bool CanYieldBetween(long from, long now) =>
            Timeline.CanYieldBetween(Elapsed(Math.Max(from, EligibleAfter ?? Started)), Elapsed(now));

        public Playing ResumeAfterHold(long duration, long now) =>
            this with { Started = Started + duration, EligibleAfter = now };
    }

    private static ReactionTimeline Clip(int ms) => new(false, new ReactionTimeline.Part(ms, false, 0, 1));
    // Discrete easing: pass quickly through the in-between drawings and let the
    // held pose read. This changes the exposure, not the artwork or its anchor.
    private static ReactionTimeline DrawnGesture(int enterMs, int holdMs, int returnMs, int restMs = 0)
    {
        ReactionTimeline.Part[] drawings = [new(enterMs, false, 0, 0, 0), new(holdMs, false, 0, 0, 1),
            new(returnMs, false, 0, 0, 2)];
        return new(false, restMs == 0 ? drawings : [.. drawings, new(restMs, true, 0, 0, ShowResting: true)]);
    }

    // Two distinct intentions: notice the window, then turn back to the
    // person before greeting with a front-facing smile and chest gesture.
    // The hands stay down through the turning phase. The smile lingers as
    // the hand lowers, before the existing neutral hand-off. Keep total
    // timing and the established three-cell custom-pack playback unchanged.
    private const int ConversationOpenDrawnMs = 980;
    private const int ConversationOpenGreetingStartMs = 130 + 115 + 135;
    private static readonly ReactionTimeline ConversationOpenTimeline = new(false,
        new(130, false, 0, 0, 0), new(115, false, 0, 0, 3), new(135, false, 0, 0, 2),
        new(480, false, 0, 0, 1), new(120, false, 0, 0, 4),
        new(500, true, 0, 0, ShowResting: true));

    // Same 200/600/220 ms user-facing duration and protected boundary. The
    // return leads with the adjacent drawn closed-eye pose, then two separate
    // recovery drawings. The uneven position increments produce an ease.
    private static readonly ReactionTimeline BowTimeline = new(false,
        new(60, false, 0, 0, 0), new(65, false, 0, 0, 1), new(75, false, 0, 0, 2),
        new(600, false, 0, 0, 3), new(65, false, 0, 0, 2),
        new(85, false, 0, 0, 4), new(70, false, 0, 0, 5));
    // Ten 60 ms exposures include real drawn intermediate raises/lowers,
    // a repeat of the outward wrist pose, and the exact normal image. The
    // whole old 600 ms greeting remains protected, including its final rest.
    private static readonly ReactionTimeline WaveTimeline = new(false,
        new(60, false, 0, 0, 0), new(60, false, 0, 0, 6), new(60, false, 0, 0, 1),
        new(60, false, 0, 0, 2), new(60, false, 0, 0, 3), new(60, false, 0, 0, 2),
        new(60, false, 0, 0, 4), new(60, false, 0, 0, 6), new(60, false, 0, 0, 5),
        new(60, false, 0, 0, 7));

    // Grounded anticipation, push, ascent, apex, descent, contact,
    // absorption, recovery and exactly the normal drawing. All phases
    // retain the original protected 650ms, authored cells at >=60ms.
    private static readonly ReactionTimeline JumpTimeline = new(false,
        new(60, false, 0, 0, 0), new(65, false, 0, 0, 1),
        new(60, false, 0, 0, 2), new(60, false, 0, 0, 3),
        new(80, false, 0, 0, 4), new(60, false, 0, 0, 5),
        new(60, false, 0, 0, 6), new(65, false, 0, 0, 1),
        new(60, false, 0, 0, 0), new(80, false, 0, 0, 7));

    private static readonly IReadOnlyDictionary<MotionId, MotionData> MotionDataRegistry =
        new System.Collections.ObjectModel.ReadOnlyDictionary<MotionId, MotionData>(new Dictionary<MotionId, MotionData>
        {
            [MotionId.Bow] = new(LocalMotionCells.Startup, BowTimeline, 30),
            [MotionId.CustomStartupBow] = new(LocalMotionCells.Startup, DrawnGesture(200,600,220), 30),
            [MotionId.CustomCloseBow] = new(LocalMotionCells.Close, DrawnGesture(115,400,120), 50)
        });

    // The accepting-speech downward glance uses the same actual eye/face
    // drawings as directional look, with its original 800ms protected span.
    // The live path may inherit a previously displayed directional cell; the
    // normal-start preview contains the same expected 180ms entry and return.
    private static readonly ReactionTimeline ReviewTimeline = new(false,
        new(60,false,0,0,0),new(60,false,0,0,10),new(60,false,0,0,11),
        new(ReviewReturnMs-180,false,0,0,12),
        new(45,false,0,0,11),new(45,false,0,0,10),new(800-ReviewReturnMs-90,false,0,0,0));

    // Concern leads with expression, then coordinated shoulder/sleeve/hand
    // gathering, actual contact, release and exact normal recovery.
    // Keep the old 800ms protected span; all authored exposures >=60ms.
    private static readonly ReactionTimeline FailedTimeline = new(false,
        new(60,false,0,0,0),new(60,false,0,0,1),new(60,false,0,0,2),
        new(70,false,0,0,3),new(70,false,0,0,4),new(230,false,0,0,5),
        new(65,false,0,0,6),new(65,false,0,0,7),new(60,false,0,0,8),new(60,false,0,0,9));
    private static readonly ReactionTimeline FarewellTimeline = Clip(700);
    private static ReactionTimeline.Part[] BlinkCells(int closeMs, int closedMs, int openMs) =>
        [new(closeMs, false, 0, 0, 0), new(closedMs, false, 0, 0, 1), new(openMs, false, 0, 0, 0)];

    private static readonly ReactionTimeline EyeBlinkTimeline = new(false, BlinkCells(40, 90, 50));
    private static readonly ReactionTimeline DoubleBlinkTimeline = new(false,
        [.. BlinkCells(40, 90, 50), new(130, true, 0, 0, ShowResting: true), .. BlinkCells(35, 65, 45)]);
    private static readonly ReactionTimeline EyeGlanceTimeline = new(false,
        new(65, false, 0, 0, 0), new(85, false, 0, 0, 1), new(850, true, 0, 0, 2),
        new(85, false, 0, 0, 1), new(65, false, 0, 0, 0));
    private static readonly ReactionTimeline BreezeTimeline = new(false,
        new(200, false, 0, 0, 0), new(520, true, 0, 0, 1), new(260, false, 0, 0, 2));
    private static readonly ReactionTimeline ConfusionTimeline = new(false,
        new(100, false, 0, 0, 0), new(110, false, 0, 0, 1), new(110, false, 0, 0, 2),
        new(110, false, 0, 0, 3), new(130, false, 0, 0, 4), new(120, false, 0, 0, 5),
        new(60, true, 0, 0, ShowResting: true));
    private static readonly ReactionTimeline RestingTimeline = new(true, new ReactionTimeline.Part(1000, true, 0, 0));

    // Custom packs lack neutral internal frames; declare their safe phases with the same motion.
    private static readonly IReadOnlyDictionary<ReactionPose, MotionDefinition> Motions =
        new MotionDefinition[]
        {
            new(ReactionPose.Still, "frozen", RestingTimeline,
                Preview: [new("rest", "通常の静止", "演出がないときの基準姿勢。動作オフや一部の待機・切替でも表示")]),
            new(ReactionPose.Idle, "idle", new(true,
                new(4650, true, 0, 4650d / 4800), new(150, false, 4650d / 4800, 1)),
                new(true, new(800, true, 0, 0), new(200, false, 0, 1)),
                Preview: [new("idle-blink-legacy", "従来の瞬き", "標準立ち絵の旧方式。通常待機では再生しない", StartMs: 4650)], RestingOnStandard: true),
            new(ReactionPose.Thinking, "thinking", new(true,
                new(WaitingRestMs, true, 0, 4d / 48),
                new(WaitingEnterMs, false, 4d / 48, 20d / 48),
                new(WaitingHoldMs, false, 24d / 48, 24d / 48),
                new(WaitingReturnMs, false, 28d / 48, 44d / 48),
                new(WaitingCycleMs - WaitingRestMs - WaitingMotionMs, true, 44d / 48, 1)),
                new(true, new(WaitingRestMs, true, 0, 0), new(CustomWaitingMotionMs, false, 0, 1),
                    new(WaitingCycleMs - WaitingRestMs - CustomWaitingMotionMs, true, 0, 0)),
                Aim: Aim.Wait, Preview: [new("thinking", "思案", "送った発言への回答を待っている間の思案", StartMs: WaitingRestMs, LengthMs: WaitingMotionMs)]),
            new(ReactionPose.Unread, "unread", new(true,
                new(UnreadFrontMs, true, 0, UnreadGlanceStart), new(UnreadCycleMs - UnreadFrontMs, false, UnreadGlanceStart, 1)),
                new(true, new(6000, true, 0, 0), new(1000, false, 0, 1)),
                UnreadLookFrom: UnreadGlanceStart, Preview: [
                    new("unread-front", "未読時の正面", "未読発言がある間の正面の待機姿勢", LengthMs: 1000),
                    new("unread-left", "未読を左に見る", "未読待機中、左側にある未読の表示へ視線を向ける", StartMs: 5800, X: -1),
                    new("unread-right", "未読を右に見る", "未読待機中、右側にある未読の表示へ視線を向ける", StartMs: 5800, X: 1),
                    new("unread-up", "未読を上に見る", "未読待機中、上側にある未読の表示へ視線を向ける", StartMs: 5800, Y: -1),
                    new("unread-down", "未読を下に見る", "未読待機中、下側にある未読の表示へ視線を向ける", StartMs: 5800, Y: 1)
                ]),
            new(ReactionPose.Look, "waiting", new(false,
                new(GazeIntroMs, false, 0, 1), new(1, true, 1, 1)), Aim: Aim.Cursor, DirectArtwork: "look",
                Preview: [
                    new("look-left", "左への視線追従", "左側のカーソルや周囲のウィンドウを目で追う", X: -1),
                    new("look-right", "右への視線追従", "右側のカーソルや周囲のウィンドウを目で追う", X: 1),
                    new("look-up", "上への視線追従", "上側のカーソルや周囲のウィンドウを目で追う", Y: -1),
                    new("look-down", "下への視線追従", "下側のカーソルや周囲のウィンドウを目で追う", Y: 1)
                ]),
            new(ReactionPose.Wave, LocalMotionCells.Wave, WaveTimeline, Clip(600), Visible: true, PreferredIntervalMs: 30,
                Preview: [new("wave", "手振り", "キャラクターのクリック以外で会話窓を開いたときの挨拶")]),
            new(ReactionPose.Farewell, "farewell", FarewellTimeline, Visible: false,
                Preview: [new("farewell", "お別れ", "キャラクターのクリック以外で会話窓を閉じるとき、または通常終了時")]),
            new(ReactionPose.Review, "review", ReviewTimeline, Clip(800), StandardArtwork: LocalMotionCells.DirectionalLook,
                Preview: [new("review", "内容確認", "中継が発言を受け付け、回答待ちに入るときに下を向く")]),
            new(ReactionPose.Failed, LocalMotionCells.Failed, FailedTimeline, Clip(800), PreferredIntervalMs: 30,
                Preview: [new("failed", "困り顔", "送信が拒否されたときなど、送信エラーを知らせる表情")]),
            new(ReactionPose.Jump, LocalMotionCells.Jump, JumpTimeline, Clip(650), Coalesce: true, PreferredIntervalMs: 30,
                Preview: [new("jump", "跳ねる", "新しいアシスタント発言が届いたときに跳ねる")]),
            new(ReactionPose.Shutdown, "farewell", FarewellTimeline, PreviewAlias: ReactionPose.Farewell),
            new(ReactionPose.StartupBow, DataId: MotionId.Bow, CustomDataId: MotionId.CustomStartupBow,
                ShutdownPlaybackLimitMs: 710, Preview: [new("startup-bow", "起動時のお辞儀", "アプリ起動後、最初の表示が整ったときの挨拶")]),
            new(ReactionPose.MenuPeek, LocalMotionCells.TiltRight, DrawnGesture(enterMs: 120, holdMs: 480, returnMs: 140),
                Coalesce: true, WhileMenuOpen: true, LeftArtwork: LocalMotionCells.TiltLeft, ShutdownPlaybackLimitMs: 580,
                Preview: [new("head-tilt", "右の首傾げ", "右クリックメニューを開いたときの右向きの首傾げ"),
                    new("head-tilt-left", "左の首傾げ", "右クリックメニューを開いたときの左向きの首傾げ", FaceLeft: true)]),
            new(ReactionPose.ConversationOpen, LocalMotionCells.PeekRight, ConversationOpenTimeline,
                CustomTimeline: DrawnGesture(enterMs: 115, holdMs: 400, returnMs: 120, restMs: 500),
                Visible: true, LeftArtwork: LocalMotionCells.PeekLeft, ShutdownPlaybackLimitMs: 440,
                Preview: [new("peek-right", "右の会話窓を見る", "キャラクターをクリックして右側の会話窓を開くとき", LengthMs: ConversationOpenDrawnMs),
                    new("peek-left", "左の会話窓を見る", "キャラクターをクリックして左側の会話窓を開くとき", FaceLeft: true, LengthMs: ConversationOpenDrawnMs)]),
            new(ReactionPose.ConversationClose, DataId: MotionId.Bow, CustomDataId: MotionId.CustomCloseBow,
                Visible: false, ShutdownPlaybackLimitMs: 450, RestAfterMs: 500,
                Preview: [new("conversation-close", "会話窓を閉じる仕草", "キャラクターをクリックして会話窓を閉じるとき")]),
            new(ReactionPose.EyeBlink, EyeBlinkArtwork, EyeBlinkTimeline,
                Preview: [new("blink", "瞬き", "標準立ち絵の通常待機と新着ありの正面待機で、目元だけで一度瞬く")], PreferredIntervalMs: 30),
            new(ReactionPose.EyeGlance, LocalMotionCells.GlanceRight, EyeGlanceTimeline, LeftArtwork: LocalMotionCells.GlanceLeft, Preview: [
                new("glance-left", "左へちらり", "通常待機で左に注意が向き、一拍見てから戻る", FaceLeft: true),
                new("glance-right", "右へちらり", "通常待機で右に注意が向き、一拍見てから戻る")
            ]),
            new(ReactionPose.EyeBlinkDouble, EyeBlinkArtwork, DoubleBlinkTimeline,
                Preview: [new("double-blink", "二度瞬き", "通常待機でときどき、開眼を挟んで二度瞬く")], PreferredIntervalMs: 30),
            new(ReactionPose.Breeze, LocalMotionCells.Breeze, BreezeTimeline,
                Preview: [new("breeze", "そよ風に気づく", "通常待機で毛先の揺れに気づき、風上を見る")]),
            new(ReactionPose.Confusion, LocalMotionCells.Confusion, ConfusionTimeline,
                Context: ContextualReactionKind.Confusion, PreferredIntervalMs: 30,
                Preview: [new("confusion", "履歴の変遷に慌てる", "短時間に実履歴表示が何度も変わって追い切れないとき、または複数の配信済み回答待ちが継続したとき")]),
            new(ReactionPose.WorkActivity, WorkActivityCells.Artwork, WorkActivityCells.ResearchPreview(),
                Preview: [new("work-research", "巻物で調査する", "確認済みの初回一覧や明示履歴の実照合が一定時間続くとき")], PreferredIntervalMs: 30)
        }.ToDictionary(motion => motion.Pose);

    internal static readonly IReadOnlyDictionary<string, PreviewMotion> PreviewMotions = BuildPreviewCatalog();

    private static IReadOnlyDictionary<string, PreviewMotion> BuildPreviewCatalog()
    {
        var catalog = new Dictionary<string, PreviewMotion>(StringComparer.Ordinal);
        foreach (var definition in Motions.Values)
        {
            if (definition.PreviewAlias is { } alias)
            {
                var canonical = Motions[alias];
                if (definition.Preview is not null || canonical.Preview is not { Length: > 0 } ||
                    definition.Artwork != canonical.Artwork || definition.Timeline != canonical.Timeline ||
                    definition.LeftArtwork != canonical.LeftArtwork)
                    throw new InvalidOperationException("An aliased preview must share the same rendering definition.");
                continue;
            }
            if (definition.Preview is not { Length: > 0 } bindings)
                throw new InvalidOperationException($"Motion {definition.Pose} has no preview definition.");
            foreach (var binding in bindings)
            {
                var timeline = definition.Aim == Aim.Cursor ? LookArtContinuation.Preview(binding.X,binding.Y) : definition.Timeline;
                var length = binding.LengthMs ?? timeline.Duration - binding.StartMs;
                if (binding.StartMs < 0 || length <= 0 || length > timeline.Duration - binding.StartMs ||
                    string.IsNullOrWhiteSpace(binding.JapaneseName) || string.IsNullOrWhiteSpace(binding.Purpose))
                    throw new InvalidOperationException($"Invalid one-shot preview metadata: {binding.Key}");
                var artwork = binding.FaceLeft ? definition.LeftArtwork ?? throw new InvalidOperationException(
                    $"Missing left artwork for {binding.Key}") : definition.Artwork;
                if (definition.Aim == Aim.Cursor) artwork = LocalMotionCells.DirectionalLook;
                else if (definition.StandardArtwork is { } standard) artwork = standard;
                if (!catalog.TryAdd(binding.Key, new(binding.Key, binding.JapaneseName, binding.Purpose, artwork,
                    timeline, binding.StartMs, length, binding.X, binding.Y)))
                    throw new InvalidOperationException($"Duplicate preview key: {binding.Key}");
            }
        }
        var transitions = WorkActivityCells.TransitionPreview();
        catalog.Add("work-transitions", new("work-transitions", "巻物を共有する作業姿勢",
            "読む・筆・術式の連続遷移（作成・術式は実状態源未提供のため通常再生しない）",
            WorkActivityCells.Artwork, transitions, 0, transitions.Duration));
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, PreviewMotion>(catalog);
    }

    private static string ArtworkOf(MotionDefinition motion, bool faceLeft) =>
        faceLeft ? motion.LeftArtwork ?? motion.Artwork : motion.Artwork;

    private Playing Start(MotionDefinition motion, long now, bool faceLeft = false) =>
        !customArtwork && motion.RestingOnStandard
            ? new(motion, RestingTimeline, now, "frozen")
            : new(motion, (customArtwork ? motion.CustomData?.Timeline ?? motion.CustomTimeline ?? motion.Timeline : motion.Timeline).WithRest(motion.RestAfterMs),
                now, customArtwork ? motion.CustomData?.Artwork ?? ArtworkOf(motion, faceLeft) : ArtworkOf(motion, faceLeft));

    private Playing Start(ReactionPose pose, long now) => Start(Motions[pose], now);

    // The selector owns frequencies and recent selections, not artwork or playback.
    private readonly IdleReactionSelection _idleSelection = new(nextRandom ?? Random.Shared.Next);
    private readonly ContextualReactionSelection _contextSelection = new();
    private readonly ContextualInferenceBoundary _contextInference = new(contextualInference, contextualInferenceBudgetMs);
    internal Action<string,string>? MotionTrace { get; set; }
    internal bool ContextualInferenceCompleted => _contextInference.HasCompletedInference;
    private ContextualReactionKind? _playingContext;
    private ContextualFeature _playingContextFeatures;
    private (ContextualReactionSelection.Offer Offer, MotionDefinition Motion)? _preparedConfusion;
    internal ContextualFeature PlayingContextFeatures => _playingContextFeatures;
    private readonly WorkActivityPlayback _workPlayback = new();
    private bool _directCursor;
    public void ObserveReaderActivity(string? operationId, long expiresAt, long now)
    {
        if (!_stopped && !IsClosing) _contextSelection.ObserveReaderActivity(operationId, expiresAt, now);
    }
    private bool WorkArtworkAvailable() => !customArtwork && idleArtworkAvailable?.Invoke(WorkActivityCells.Artwork) == true;
    private void EndWork(long now)
    {
        if (!_workPlayback.Active && _playingContext != ContextualReactionKind.ReaderResearch) return;
        _workPlayback.Cancel();
        EndContextual(now);
    }
    private long? _contextYieldRequestedAt;
    private readonly HashSet<ContextualReactionKind> _observedUnavailableContextArtwork = [];

    // Only these short-lived observations enter the selector. The ordinary
    // waiting pose continues to use its existing local acceptance bookkeeping.
    public void ObserveHistoryMovement(long inputAt, long committedAt, double signedUnits)
    {
        if (_enabled && !_stopped && !IsClosing && _suspension == Suspension.None && !_panelInputHeld &&
            (_lastProtectedPanelInputAt is not long protectedAt || inputAt > protectedAt))
        {
            _contextSelection.ObserveMovement(inputAt, committedAt, signedUnits);
            MotionTrace?.Invoke("evidence", _contextSelection.Diagnose(committedAt));
        }
        else MotionTrace?.Invoke("evidence-rejected", $"enabled={_enabled} closing={IsClosing} suspension={_suspension} held={_panelInputHeld} protectedAge={(_lastProtectedPanelInputAt is long at ? committedAt-at : -1)}");
    }

    // During a confirmed rapid-history response, sampling must not depend
    // on the dispatcher becoming idle. This is a read-only request for the
    // existing player, never a separate pose or synchronous render on input.
    internal bool NeedsPriorityHistoryFrame(long nowMs)
    {
        if (!_enabled || _stopped || IsClosing || _suspension != Suspension.None ||
            customArtwork || !_contextSelection.RapidMovementActive(nowMs))
            return false;
        // A reader may already be holding the scroll when input becomes
        // rapid. Service its authored stowing path through the same bounded
        // frame wake before any new response can be considered. Do not
        // replace the prop instantly or queue a confusion until it ends.
        // Even a suppressed candidate may need to yield passive gaze or
        // service a safe boundary. Artwork loading stays in the render path.
        return _startupObserved && !_menuOpen && !_panelInputHeld &&
            nowMs >= _protectedPanelInputUntil &&
            (_workPlayback.Active || automaticConfusionEnabled &&
                (_playingContextFeatures.HasFlag(ContextualFeature.RapidVisibleHistory) ||
                 !_observedUnavailableContextArtwork.Contains(ContextualReactionKind.Confusion)));
    }

    public void ResetHistoryMovement() => _contextSelection.ResetMovement();

    public void ObserveAwaitingReplies(int? confirmedCount, long requestedAt, long receivedAt)
    {
        if (!_stopped && !IsClosing)
            _contextSelection.ObserveAwaiting(confirmedCount, requestedAt, receivedAt);
    }

    private void EndContextual(long nowMs)
    {
        if (_playingContext is not { } context) return;
        var ended = _finite is { } active ? Math.Min(nowMs, active.Started + active.Timeline.Duration) : nowMs;
        _contextSelection.End(context, ended);
        _idleSelection.NoteSharedEnd(ended);
        _playingContext = null;
        _playingContextFeatures = ContextualFeature.None;
        _contextYieldRequestedAt = null;
    }

    private MotionDefinition? ResolveContextualMotion(ContextualReactionKind kind)
    {
        // Gate availability before selection (not after it reserves visual
        // priority), and before ordinary gaze suppression checks it.
        if (kind == ContextualReactionKind.Confusion && !automaticConfusionEnabled) return null;
        // Missing/unsupported artwork remains a no-op, never a substituted
        // pose or a consumed cooldown.
        var motion = Motions.Values.SingleOrDefault(definition => definition.Context == kind);
        if (motion is not null && !customArtwork && LocalMotionCells.Contains(motion.Artwork) &&
            idleArtworkAvailable?.Invoke(motion.Artwork) == true)
        {
            _observedUnavailableContextArtwork.Remove(kind);
            return motion;
        }
        _observedUnavailableContextArtwork.Add(kind);
        return null;
    }
    private Playing? _idleGesture;
    private long? _idleYieldRequestedAt;
    private long _panelInputUntil, _protectedPanelInputUntil, _unreadTransitionUntil;
    private long? _lastProtectedPanelInputAt;
    private bool _panelInputHeld;
    private ReactionPose? _idleContext;

    public void ObservePanelInput(long nowMs, bool historyWheel = false)
    {
        _panelInputUntil = Math.Max(_panelInputUntil, nowMs + PanelInputGraceMs);
        if (!historyWheel)
        {
            _protectedPanelInputUntil = Math.Max(_protectedPanelInputUntil, nowMs + PanelInputGraceMs);
            _lastProtectedPanelInputAt = nowMs;
            _contextSelection.ResetMovement();
        }
        _contextInference.Discard();
    }

    public void ObservePanelInputHeld(bool active, long nowMs)
    {
        if (active != _panelInputHeld)
        {
            // Held input/IME never creates or resurrects a rapid-scroll
            // offer from a wheel whose deferred layout committed late.
            _contextSelection.ResetMovement();
            _lastProtectedPanelInputAt = nowMs;
        }
        _panelInputHeld = active;
        if (active) _contextInference.Discard();
    }

    private void EndIdleGesture(long nowMs)
    {
        if (_idleGesture is { } gesture)
            _idleSelection.End(nowMs, gesture.Started + gesture.Timeline.Duration);
        _idleGesture = null;
        _idleYieldRequestedAt = null;
    }

    private readonly HashSet<string> _accepted = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _awaitingReplies = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Queued> _pending = [];
    private Playing? _finite, _background;
    private ReactionPose _wanted = ReactionPose.Idle;
    private long _wantedSince;
    private ReactionPose? _lastGreeting;
    private long _lastGreetingAt;
    private bool _unread, _visible, _startupObserved, _menuOpen;
    private long? _windowMoved;
    private (double X, double Y) _windowTarget;
    private (double X, double Y)? _cursor;
    private (double X, double Y) _lastLookTarget;
    private bool _lastLookDirect;
    private readonly LookArtContinuation _lookArt = new();
    private long _suspendedAt;
    private ReactionFrame? _heldFrame;
    private Suspension _suspension;
    private bool _enabled = true, _stopped;
    private long? _closingAt;
    private bool _farewellStarted;

    public bool WaitingForReply => _awaitingReplies.Count > 0;
    public bool ShutdownReady { get; private set; }
    public bool IsClosing => _closingAt.HasValue;

    internal static bool ShowsUnreadGlance(double progress) => progress >= UnreadGlanceStart && progress < 1;



    public void SetUnread(bool hasUnread, long nowMs)
    {
        if (_stopped) return;
        // Existing unread is passive background demand, not a continuing
        // prohibition on reacting to the user's current history operation.
        // A newly observed unread transition can request a safe yield.
        if (hasUnread && !_unread)
        {
            _unreadTransitionUntil = nowMs + PanelInputGraceMs;
            _contextSelection.ResetMovement();
            if (_playingContextFeatures.HasFlag(ContextualFeature.RapidVisibleHistory))
                _contextYieldRequestedAt ??= nowMs;
        }
        _unread = hasUnread;
        Advance(nowMs);
    }

    public void ObserveVisibility(bool visible) => _visible = visible;

    public void ObserveStartup(bool initialized, bool firstFrameRendered, long nowMs)
    {
        if (_startupObserved || !initialized || !firstFrameRendered || _stopped || IsClosing) return;
        _startupObserved = true;
        Request(ReactionPose.StartupBow, nowMs);
    }

    public void ObserveMenu(bool open, double menuOffsetX, long nowMs)
    {
        if (_stopped || IsClosing || _menuOpen == open) return;
        _menuOpen = open;
        if (open)
        {
            // Zero (centered or unavailable) chooses left consistently.
            Request(ReactionPose.MenuPeek, nowMs, faceLeft: !(menuOffsetX < 0));
        }
        else Advance(nowMs);
    }

    public void ConversationChanged(bool wasVisible, bool visible, long nowMs,
        bool waveOnOpen = true, bool mascotClick = false, double conversationOffsetX = 0)
    {
        if (_stopped || wasVisible == visible) return;
        _visible = visible;
        var pose = (visible, mascotClick) switch
        {
            (true, true) => ReactionPose.ConversationOpen,
            (false, true) => ReactionPose.ConversationClose,
            (true, false) => ReactionPose.Wave,
            _ => ReactionPose.Farewell
        };
        if (visible && !waveOnOpen && !mascotClick)
        {
            _lastGreeting = null;
            Advance(nowMs);
            return;
        }
        if (!_enabled || IsClosing || (_lastGreeting == pose && nowMs - _lastGreetingAt < 800))
        {
            Advance(nowMs);
            return;
        }
        _lastGreeting = pose;
        _lastGreetingAt = nowMs;
        Request(pose, nowMs, faceLeft: conversationOffsetX < 0);
    }

    public void SendAccepted(string requestId, long nowMs)
    {
        if (_stopped || !_accepted.Add(requestId)) return;
        _awaitingReplies.Add(requestId);
        Request(ReactionPose.Review, nowMs);
    }

    public void Receive(IReadOnlyList<ChatMessage> newAssistantRows, long nowMs)
    {
        if (_stopped || newAssistantRows.Count == 0) return;
        var answered = false;
        foreach (var row in newAssistantRows)
            if (row.InReplyTo is not null)
            {
                _awaitingReplies.Remove(row.InReplyTo);
                answered = true;
            }
        // This entry receives newly confirmed local relay rows, not a cloud
        // polling guess. A proactive arrival (no InReplyTo) is unrelated.
        if (answered) _contextSelection.InvalidateAwaitingAfterReply(nowMs);
        Request(ReactionPose.Jump, nowMs);
    }

    public void Fail(long nowMs) => Request(ReactionPose.Failed, nowMs);

    public void SetEnabled(bool enabled, long nowMs)
    {
        if (_stopped || _enabled == enabled) return;
        _enabled = enabled;
        ClearVisuals(nowMs);
        _lastGreeting = null;
        if (!enabled && IsClosing) ShutdownReady = true;
        Advance(nowMs);
    }

    public void Suspend(bool suspended, long nowMs, bool dragging = false)
    {
        if (_stopped || IsClosing) return;
        var next = !suspended ? Suspension.None : dragging ? Suspension.Drag : Suspension.Hold;
        if (_suspension == next) return;
        _contextInference.Discard();
        if (_suspension == Suspension.None)
        {
            _idleSelection.Leave();
            EndIdleGesture(nowMs);
            _contextSelection.ResetMovement();
            _lastProtectedPanelInputAt = nowMs;
            _suspendedAt = nowMs;
            if (next == Suspension.Hold && _workPlayback.Active)
                _heldFrame = _workPlayback.Frame(nowMs);
            else
            {
                EndWork(nowMs);
                Advance(nowMs, allowIdle: false);
                var active = _finite ?? _background;
                if (next == Suspension.Hold && active is { } protectedMotion && protectedMotion.InProtectedPhase(nowMs))
                    _heldFrame = Frame(protectedMotion, nowMs, _finite is null);
                else if (_finite is null)
                    _background = null;
            }
        }

        if (next == Suspension.Drag)
        {
            EndWork(nowMs);
            EndContextual(nowMs);
            _contextSelection.ResetMovement();
            _finite = _background = null;
            _lookArt.Reset();
            _heldFrame = null;
            _pending.Clear();
        }
        else if (next == Suspension.None)
        {
            _contextSelection.ResetMovement();
            _lastProtectedPanelInputAt = nowMs;
            var duration = nowMs - _suspendedAt;
            var resume = _suspension == Suspension.Hold && duration <= HoldLimitMs && _heldFrame.HasValue;
            if (!resume) { EndWork(nowMs); EndContextual(nowMs); }
            else _workPlayback.ResumeAfterHold(duration);
            _finite = resume && _finite is { } finite ? finite.ResumeAfterHold(duration, nowMs) : null;
            _background = resume && _background is { } background ? background.ResumeAfterHold(duration, nowMs) : null;
            if (resume) _lookArt.Pause(duration); else _lookArt.Reset();
            _heldFrame = null;
        }
        _cursor = null;
        _directCursor = false;
        _windowMoved = null;
        _suspension = next;
        Advance(nowMs);
    }

    public void BeginShutdown(long nowMs, bool animate)
    {
        if (IsClosing || _stopped) return;
        _closingAt = nowMs;
        _contextInference.Discard();
        _contextSelection.ResetMovement();
        EndWork(nowMs);
        EndContextual(nowMs);
        _idleSelection.Leave();
        _pending.Clear();
        if (_suspension != Suspension.None) _finite = _background = null;
        _lookArt.Reset();
        _heldFrame = null;
        _suspension = Suspension.None;
        if (!animate || !_enabled)
        {
            ShutdownReady = true;
            return;
        }
        Advance(nowMs);
    }

    public void Stop()
    {
        _stopped = true;
        _contextSelection.Reset();
        _preparedConfusion = null;
        _playingContext = null;
        _playingContextFeatures = ContextualFeature.None;
        ClearVisuals();
        _awaitingReplies.Clear();
        _accepted.Clear();
        _unread = false;
        if (IsClosing) ShutdownReady = true;
    }

    private void ClearVisuals(long? nowMs = null)
    {
        _preparedConfusion = null;
        _contextInference.Discard();
        _idleSelection.Leave();
        if (nowMs is long time)
        {
            EndIdleGesture(time);
            EndWork(time);
            EndContextual(time);
        }
        else { _idleGesture = null; _workPlayback.Cancel(); }
        _contextSelection.ResetMovement();
        _pending.Clear();
        _finite = _background = null;
        _lookArt.Reset();
        _heldFrame = null;
        _cursor = null;
        _directCursor = false;
        _windowMoved = null;
    }

    public void ObserveCursor((double X, double Y)? direction, bool direct = true)
    {
        if (_stopped || IsClosing) return;
        _cursor = direction is { } target ? Normalize(target.X, target.Y) : null;
        _directCursor = direct && _cursor.HasValue;
    }

    public void ObserveWindow(double x, double y, long nowMs)
    {
        if (!WaitingForReply || !_enabled || _suspension != Suspension.None || _stopped || IsClosing) return;
        if (!double.IsFinite(x) || !double.IsFinite(y)) return;
        if (Normalize(x, y) is { } target)
        {
            _windowTarget = target;
            _windowMoved = nowMs;
        }
        else if (_windowMoved is long moved && nowMs - moved < WindowGazeHoldMs)
            _windowMoved = nowMs - WindowGazeHoldMs;
    }

    private static (double X, double Y)? Normalize(double x, double y)
    {
        var length = double.Hypot(x, y);
        return double.IsFinite(length) && length >= .001 ? (x / length, y / length) : null;
    }

    // Non-rendering status updates may advance already playing reactions
    // and background demand but may never start an unshown confusion.
    // The desktop uses deferConfusionPresentation for the actual image
    // assignment; virtual tests/sample consumers commit at their sample time.
    public ReactionFrame Sample(long nowMs, bool deferConfusionPresentation = false, bool allowConfusionStart = true)
    {
        _preparedConfusion = null;
        Advance(nowMs, allowConfusionStart: allowConfusionStart);
        if (_preparedConfusion is { } prepared)
        {
            if (deferConfusionPresentation)
                return Frame(Start(prepared.Motion, nowMs), nowMs, false) with { RequiresPresentationCommit = true };
            CommitPreparedConfusion(nowMs);
        }
        if (!_enabled || _stopped || ShutdownReady)
            return Frame(Start(ReactionPose.Still, nowMs), nowMs, false);
        if (_suspension != Suspension.None)
            return _heldFrame ?? Frame(Start(ReactionPose.Still, nowMs), nowMs, false);

        if (_finite is { } finite)
            return Frame(finite, nowMs, false);
        if (_workPlayback.Active)
            return _workPlayback.Frame(nowMs);
        if (_idleGesture is { } gesture)
            return Frame(gesture, nowMs, false);
        return Frame(_background ?? Start(ReactionPose.Idle, nowMs), nowMs, true);
    }

    // Called on the same UI thread immediately before assigning the prepared
    // ImageSource. Recheck the actual monotonic time after artwork creation;
    // the selected episode remains unconsumed until this instant.
    internal bool CommitPreparedConfusion(long nowMs)
    {
        if (_preparedConfusion is not { } prepared) return false;
        _preparedConfusion = null;
        var offer = prepared.Offer;
        var valid = _enabled && !_stopped && !IsClosing && _suspension == Suspension.None &&
            !_menuOpen && !_panelInputHeld && nowMs >= _protectedPanelInputUntil &&
            nowMs >= _unreadTransitionUntil && !_workPlayback.Active && _finite is null &&
            !_pending.Any(p=>p.Definition.WhileMenuOpen == _menuOpen) &&
            CanLeaveBackground(offer.EligibleAt,nowMs) &&
            _contextSelection.TryStart(offer,nowMs);
        MotionTrace?.Invoke("presentation", $"cause={offer.Features} accepted={valid} deadlineRemaining={offer.ValidUntil-nowMs}");
        if (!valid) return false;
        _playingContext = offer.Kind;
        _playingContextFeatures = offer.Features;
        _contextYieldRequestedAt = null;
        _finite = Start(prepared.Motion,nowMs);
        _background = null;
        return true;
    }

    private ReactionFrame Frame(Playing play, long now, bool background)
    {
        var span = play.Timeline;
        var elapsed = play.Elapsed(now);
        var phase = span.PhaseTime(elapsed);
        var definition = play.Definition;
        var interval = customArtwork && LocalMotionCells.UsesLegacyPackProgress(play.Artwork)
            ? null : definition.SamplingInterval(customArtwork);
        if (span.ShowsResting(elapsed))
        {
            _lookArt.Reset();
            return new(ReactionPose.Still, phase, span.Duration, PreferredIntervalMs: interval);
        }
        var aim = definition.Aim;
        var gaze = aim switch
        {
            Aim.Cursor => CursorDirection(elapsed),
            Aim.Wait => WaitingDirection(elapsed),
            _ => (0.0, 0.0)
        };
        var progress = span.Progress(elapsed);
        var direct = aim == Aim.Cursor && _lastLookDirect;
        var artwork = direct ? definition.DirectArtwork ?? play.Artwork : play.Artwork;
        int cell = span.Cell(elapsed);
        int? cadence = interval;
        if (!customArtwork && (aim == Aim.Cursor || definition.StandardArtwork == LocalMotionCells.DirectionalLook))
        {
            artwork = LocalMotionCells.DirectionalLook;
            // Acceptance owns the following direction without changing
            // finite priority or its deadline. A displayed look is not
            // discarded merely because a new finite action has started.
            if (aim != Aim.Cursor && elapsed < 60 && _lookArt.Cell == 0)
                _lookArt.Reset();
            var target = aim == Aim.Cursor ? (direct ? _lastLookTarget : gaze)
                : elapsed < ReviewReturnMs ? (0d,1d) : (0d,0d);
            cell = _lookArt.Observe(target.Item1,target.Item2,now,elapsed);
            cadence = 30;
        }
        else _lookArt.Reset();
        return new(play.Pose, phase, span.Duration, gaze.Item1, gaze.Item2,
            background && !_menuOpen, progress, direct,
            artwork,
            definition.UnreadLookFrom is double from && progress >= from && progress < 1, cell, cadence);
    }

    private (double, double) CursorDirection(long elapsed)
    {
        var t = Math.Clamp((double)elapsed / GazeIntroMs, 0, 1);
        var (x, y) = _lastLookTarget;
        // Direct cursor tracking starts at neutral, even while waiting for a reply.
        // Only a passive window glance inherits the upward thinking direction.
        var fromY = !_lastLookDirect && WaitingForReply ? -1 : 0;
        return (x * t, y * t + fromY * (1 - t));
    }

    private (double, double) WaitingDirection(long elapsed)
    {
        var phase = elapsed % WaitingCycleMs;
        var motion = customArtwork ? CustomWaitingMotionMs : WaitingMotionMs;
        var sinceRest = phase - WaitingRestMs;
        var aside = sinceRest >= 0 && sinceRest < motion
            ? .28 * Math.Sin(Math.PI * sinceRest / motion) : 0;
        return (elapsed / WaitingCycleMs % 2 == 0 ? aside : -aside, -1);
    }

    private ReactionPose Demand(long nowMs)
    {
        if (_menuOpen) return ReactionPose.Still;
        // A rapidly moving history is not a request to look at the pointer.
        // A finite response may begin during the confirmed movement; use
        // neutral in its safe-boundary wait, cooldown, and recovery rather
        // than switching repeatedly between ordinary gaze and the response.
        if (!customArtwork && !_panelInputHeld && nowMs >= _protectedPanelInputUntil &&
            _contextSelection.RapidMovementActive(nowMs) &&
            ResolveContextualMotion(ContextualReactionKind.Confusion) is not null)
            return ReactionPose.Still;
        if (_cursor is { } cursor)
        {
            _lastLookTarget = cursor;
            _lastLookDirect = true;
            return ReactionPose.Look;
        }
        if (WaitingForReply && _windowMoved is long moved && nowMs - moved < WindowGazeHoldMs + GazeIntroMs)
        {
            var fade = 1 - Math.Clamp((double)(nowMs - moved - WindowGazeHoldMs) / GazeIntroMs, 0, 1);
            _lastLookTarget = (_windowTarget.X * fade, _windowTarget.Y * fade - (1 - fade));
            _lastLookDirect = false;
            return ReactionPose.Look;
        }
        if (!customArtwork && _background?.Pose == ReactionPose.Look && _lastLookDirect)
        {
            _lastLookTarget = (0,0);
            if (_lookArt.Cell != 0) return ReactionPose.Look;
        }
        if (WaitingForReply) return ReactionPose.Thinking;
        return _unread ? ReactionPose.Unread : ReactionPose.Idle;
    }

    private void Request(ReactionPose pose, long nowMs, bool faceLeft = false)
    {
        if (!_enabled || _stopped || IsClosing) return;
        _contextInference.Discard();
        Prune(nowMs);
        var spec = Motions[pose];
        if (spec.Coalesce && _pending.Any(item => item.Definition.Pose == pose)) return;
        if (_pending.Count >= MaxPending)
        {
            var greeting = _pending.FindIndex(item => item.Definition.Visible.HasValue);
            if (greeting < 0) return;
            _pending.RemoveAt(greeting);
        }
        // Remember the stage at the actual explicit close observation, not
        // its timestamp recalculated after later input holds. Only a not-yet
        // started standard M124 greeting may be omitted. A reopened window
        // removes this queued close through the existing visibility pruning.
        var observedAt = _suspension == Suspension.Hold ? _suspendedAt : nowMs;
        var skipUnstartedGreeting = !customArtwork && pose == ReactionPose.ConversationClose &&
            _finite is { Pose: ReactionPose.ConversationOpen } opening &&
            opening.Elapsed(observedAt) < ConversationOpenGreetingStartMs;
        _pending.Add(new Queued(spec, nowMs, faceLeft, skipUnstartedGreeting));
        Advance(nowMs);
    }

    private void Prune(long nowMs) => _pending.RemoveAll(item =>
        (item.Definition.WhileMenuOpen ? !_menuOpen : nowMs - item.At >= QueueLifetimeMs) ||
        item.Definition.Visible is bool desired && desired != _visible);

    private void Advance(long nowMs, bool allowIdle = true, bool allowConfusionStart = false)
    {
        if (_stopped || !_enabled || ShutdownReady) return;
        if (IsClosing)
        {
            AdvanceShutdown(nowMs);
            return;
        }
        Prune(nowMs);
        if (_suspension != Suspension.None) return;
        var eligible = _pending.FindIndex(item => item.Definition.WhileMenuOpen == _menuOpen);
        if (_workPlayback.Active)
        {
            MotionTrace?.Invoke("occupied", "reader-stow-or-play");
            var priority = eligible >= 0 || !allowIdle || _menuOpen || _panelInputHeld || nowMs < _panelInputUntil ||
                _directCursor || _unread || _contextSelection.RapidMovementActive(nowMs) ||
                (WaitingForReply && _windowMoved is long moved && nowMs - moved < WindowGazeHoldMs + GazeIntroMs);
            if (WorkArtworkAvailable())
                _workPlayback.Advance(nowMs, _contextSelection.IsReaderCurrent(nowMs), priority);
            else EndWork(nowMs);
            if (_workPlayback.Active) return;
            EndWork(nowMs);
        }
        if (_finite is { } current && current.Elapsed(nowMs) < current.Timeline.Duration)
        {
            MotionTrace?.Invoke("occupied", $"finite={current.Pose}");
            // For this one explicit close, finish the head/eye return but do
            // not begin a new chest greeting towards an already closed window.
            // No general yield boundary is added: earlier queued events,
            // unrelated gestures, custom packs and already-started greetings
            // retain their existing protected playback and queue order.
            var skipUnstartedGreeting = eligible >= 0 &&
                _pending[eligible].SkipUnstartedConversationGreeting && !_visible &&
                current.Pose == ReactionPose.ConversationOpen &&
                current.Elapsed(nowMs) >= ConversationOpenGreetingStartMs;
            var yieldForEvent = eligible >= 0 &&
                (current.CanYieldBetween(_pending[eligible].At, nowMs) || skipUnstartedGreeting);
            if (_playingContext.HasValue)
            {
                // An ordinary gaze is passive demand, not an input event. A
                // confirmed rapid-history gesture owns that passive gaze until
                // its natural end or an actual protected input/arrival.
                var scrollResponse = _playingContextFeatures.HasFlag(ContextualFeature.RapidVisibleHistory);
                var gazeYields = _cursor.HasValue && !scrollResponse;
                // Wheel continuation is the cause of a scroll response,
                // not a competing protected operation. A click/key/drag,
                // IME, unread or arrival still requests a natural yield.
                var panelYields = nowMs < (scrollResponse ? _protectedPanelInputUntil : _panelInputUntil);
                if (_menuOpen || _panelInputHeld || panelYields || (_unread && !scrollResponse) || gazeYields || eligible >= 0)
                    _contextYieldRequestedAt ??= nowMs;
                var yieldForContext = _contextYieldRequestedAt is long requestedAt &&
                    current.CanYieldBetween(requestedAt, nowMs);
                if (!yieldForEvent && !yieldForContext) return;
            }
            else if (!yieldForEvent) return;
        }
        EndContextual(nowMs);
        _finite = null;

        var demand = Demand(nowMs);
        if (demand != _wanted)
        {
            _wanted = demand;
            _wantedSince = nowMs;
        }
        // A proposal is evaluated at the existing priority/boundary, never
        // enqueued. Arrival/operation win, and an unavailable candidate
        // leaves the old idle lottery and its cadence unchanged.
        var safe = allowIdle && !customArtwork && _startupObserved
            && eligible < 0 && !_menuOpen && !_panelInputHeld && nowMs >= _protectedPanelInputUntil;
        var quiet = safe && nowMs >= _panelInputUntil;
        var readerQuiet = quiet && !_unread && demand != ReactionPose.Unread &&
            !_contextSelection.RapidMovementActive(nowMs) &&
            (demand != ReactionPose.Look || !_directCursor && !WaitingForReply);
        bool ReaderArtworkReady() => readerQuiet && _contextSelection.IsReaderCurrent(nowMs) && WorkArtworkAvailable();
        bool readerPriority = false;
        ContextualReactionSelection.Offer? ChooseContext()
        {
            var reader = _contextSelection.ProposeReader(nowMs, readerQuiet, _idleSelection.SharedReady(nowMs), ReaderArtworkReady());
            readerPriority = reader.HasValue;
            // Reader keeps its authority over quiet contextual causes, including
            // abstention. Only actual rapid-history movement can bypass ordinary
            // wheel grace, and no Reader candidate is admitted during it.
            var allowedFeatures = ContextualFeature.RapidVisibleHistory |
                (quiet && !_unread && demand != ReactionPose.Unread ? ContextualFeature.MultipleConfirmedReplies : ContextualFeature.None);
            var candidate = reader ?? _contextSelection.Propose(nowMs, safe && nowMs >= _unreadTransitionUntil,
                _idleSelection.SharedReady(nowMs), kind => ResolveContextualMotion(kind) is not null, allowedFeatures);
            // History navigation normally leaves the cursor over the history
            // panel. Do not require moving the cursor away after the gesture.
            // Other contextual evidence retains its existing gaze priority.
            if (demand == ReactionPose.Look && candidate is { Kind: ContextualReactionKind.Confusion } gazeCandidate &&
                !gazeCandidate.Features.HasFlag(ContextualFeature.RapidVisibleHistory))
                candidate = null;
            var selected = _contextInference.Select(nowMs, candidate is { } value ? [value] : []);
            MotionTrace?.Invoke("selection", $"demand={demand} safe={safe} quiet={quiet} unread={_unread} held={_panelInputHeld} protectedRemaining={Math.Max(0,_protectedPanelInputUntil-nowMs)} unreadTransitionRemaining={Math.Max(0,_unreadTransitionUntil-nowMs)} " +
                $"pendingEvent={eligible>=0} idleSharedReady={_idleSelection.SharedReady(nowMs)} reader={reader.HasValue} candidate={candidate?.Features} selected={selected?.Features} " +
                $"background={_background?.Pose} canPrepare={allowConfusionStart} canLeave={(selected is { } o && CanLeaveBackground(o.EligibleAt,nowMs))} missingAsset={_observedUnavailableContextArtwork.Contains(ContextualReactionKind.Confusion)} " +
                _contextSelection.Diagnose(nowMs));
            return selected;
        }
        var offer = ChooseContext();
        var idleEligible = quiet && !readerPriority && offer is null && demand is ReactionPose.Idle or ReactionPose.Unread;
        if (!idleEligible || _idleContext != demand)
        {
            _idleSelection.Leave();
            _idleYieldRequestedAt ??= _idleGesture.HasValue ? nowMs : null;
        }
        _idleContext = idleEligible ? demand : null;
        if (_idleGesture is { } gesture)
        {
            if (gesture.Elapsed(nowMs) < gesture.Timeline.Duration &&
                (_idleYieldRequestedAt is not long requested || !gesture.CanYieldBetween(requested, nowMs)))
                return;
            EndIdleGesture(nowMs);
            offer = ChooseContext();
        }

        if (eligible >= 0)
        {
            var leading = _pending[eligible];
            if (!CanLeaveBackground(leading.At, nowMs)) return;
            _pending.RemoveAt(eligible);
            _finite = Start(leading.Definition, nowMs, leading.FaceLeft);
            _background = null;
        }
        else if (offer is { Kind: ContextualReactionKind.ReaderResearch } research && CanLeaveBackground(research.EligibleAt, nowMs) &&
            ReaderArtworkReady() &&
            _contextSelection.TryStartReader(research, nowMs))
        {
            _playingContext = research.Kind;
            _workPlayback.Start(nowMs);
            _background = null;
        }
        else if (allowConfusionStart && offer is { Kind: ContextualReactionKind.Confusion } proposal &&
            CanLeaveBackground(proposal.EligibleAt, nowMs) &&
            ResolveContextualMotion(proposal.Kind) is { } motion &&
            _contextSelection.CanStart(proposal, nowMs))
        {
            // Reserve neither a cooldown nor a playing state. The frame
            // producer can still fail or spend longer than the valid window.
            _preparedConfusion = (proposal,motion);
            return;
        }
        else if (_background is null ||
            _background.Value.Pose != demand && CanLeaveBackground(_wantedSince, nowMs))
        {
            _lookArt.Reset();
            _background = Start(demand, nowMs);
        }

        if (!idleEligible || _finite is not null || _background is not { } background || background.Pose != demand)
            return;

        // The existing unread cycle continues underneath the eyelids. Wait for
        // a full front-facing interval without rescheduling its glance.
        var unread = demand == ReactionPose.Unread;
        var canStart = !unread || background.Timeline.PhaseTime(background.Elapsed(nowMs)) <=
            UnreadFrontMs - EyeBlinkTimeline.Duration;
        if (_idleSelection.Choose(nowMs, IsAvailable, unread, canStart) is { } choice)
            _idleGesture = Start(Motions[choice.Pose], nowMs, choice.FaceLeft) with { Artwork = SelectedArtwork(choice) };

        string SelectedArtwork(IdleReactionSelection.Candidate choice) =>
            choice.ArtworkOverride ?? ArtworkOf(Motions[choice.Pose], choice.FaceLeft);
        bool IsAvailable(IdleReactionSelection.Candidate choice) =>
            idleArtworkAvailable?.Invoke(SelectedArtwork(choice)) ?? true;
    }

    private bool CanLeaveBackground(long wantedAt, long nowMs) =>
        _background is not { } baseAction || baseAction.CanYieldBetween(wantedAt, nowMs);

    private void AdvanceShutdown(long nowMs)
    {
        var requested = _closingAt!.Value;
        if (_idleGesture is { } gesture)
        {
            _idleYieldRequestedAt ??= requested;
            if (nowMs - requested < ClosingWaitMs && !gesture.CanYieldBetween(_idleYieldRequestedAt.Value, nowMs))
                return;
            EndIdleGesture(nowMs);
        }
        if (nowMs - requested >= ClosingDeadlineMs)
        {
            ShutdownReady = true;
            return;
        }
        if (_farewellStarted)
        {
            if (_finite is not { } farewell || farewell.Elapsed(nowMs) >= farewell.Timeline.Duration)
                ShutdownReady = true;
            return;
        }
        if (nowMs - requested < ClosingWaitMs &&
            ((_finite is { } current && current.Elapsed(nowMs) <
              Math.Min(current.Timeline.Duration, current.Definition.ShutdownPlaybackLimitMs ?? int.MaxValue)) ||
             !CanLeaveBackground(requested, nowMs)))
            return;

        _background = null;
        _finite = Start(ReactionPose.Shutdown, nowMs);
        _farewellStarted = true;
    }
}

// One draw from the currently playable ordinary slots per quiet interval.
// An event cannot queue or resume an ordinary idle gesture.
internal sealed class IdleReactionSelection(Func<int, int, int> next)
{
    internal readonly record struct Candidate(ReactionPose Pose, int Weight, bool FaceLeft = false,
        bool HasCooldown = false, string? ArtworkOverride = null);
    private const int StillWeight = 1, UnreadTotalWeight = 200;
    private const int IndividualCooldownMs = 30000, SharedCooldownMs = 10000;
    private static readonly Candidate SingleBlink = new(ReactionPose.EyeBlink, 2);
    private static readonly Candidate UnreadBlink =
        SingleBlink with { Weight = 136, ArtworkOverride = CharacterReactionState.UnreadBlinkArtwork };
    private static readonly Candidate[] IdleTable =
    [
        SingleBlink,
        new(ReactionPose.EyeBlinkDouble, 1, HasCooldown: true),
        new(ReactionPose.EyeGlance, 1, FaceLeft: true, HasCooldown: true),
        new(ReactionPose.EyeGlance, 1, HasCooldown: true),
        new(ReactionPose.Breeze, 1, HasCooldown: true)
    ];
    private long? _due;
    private readonly Dictionary<Candidate, long> _lastEndByCandidate = [];
    private long? _lastNonBasicEnd;
    private Candidate? _playing;

    public bool SharedReady(long now) => _lastNonBasicEnd is not long last || now - last >= SharedCooldownMs;
    public void NoteSharedEnd(long ended) => _lastNonBasicEnd = ended;

    public void Leave()
    {
        _due = null;
    }

    public void End(long now, long naturalEnd)
    {
        if (_playing is { HasCooldown: true } candidate)
        {
            var ended = Math.Min(now, naturalEnd);
            _lastEndByCandidate[candidate] = ended;
            _lastNonBasicEnd = ended;
        }
        _playing = null;
    }

    public Candidate? Choose(long now, Func<Candidate, bool> available, bool unread = false, bool canStart = true)
    {
        if (_playing.HasValue) return null;
        _due ??= now + next(5000, 8001);
        if (now < _due.Value || !canStart) return null;

        Candidate? chosen = unread
            ? next(0, UnreadTotalWeight) < UnreadBlink.Weight && available(UnreadBlink) ? UnreadBlink : null
            : DrawNormal(now, available);
        _playing = chosen;
        _due = chosen is null ? now + next(5000, 8001) : null;
        return chosen;
    }

    private Candidate? DrawNormal(long now, Func<Candidate, bool> available)
    {
        Span<bool> eligible = stackalloc bool[IdleTable.Length];
        var total = StillWeight;
        bool sharedCoolingDown = _lastNonBasicEnd is { } last && now - last < SharedCooldownMs;
        for (int i = 0; i < IdleTable.Length; i++)
        {
            var option = IdleTable[i];
            bool coolingDown = option.HasCooldown &&
                (sharedCoolingDown || (_lastEndByCandidate.TryGetValue(option, out var ended) &&
                    now - ended < IndividualCooldownMs));
            eligible[i] = !coolingDown && available(option);
            if (eligible[i]) total += option.Weight;
        }

        var slot = next(0, total);
        for (int i = 0; i < IdleTable.Length; i++)
        {
            if (!eligible[i]) continue;
            var option = IdleTable[i];
            if (slot < option.Weight) return option;
            slot -= option.Weight;
        }
        return null; // The explicit still slot is always eligible.
    }
}
