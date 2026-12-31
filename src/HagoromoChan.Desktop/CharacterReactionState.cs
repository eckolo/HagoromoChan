using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

internal enum ReactionPose { Still, Idle, Unread, Thinking, Look, Farewell, Wave, Review, Failed, Jump, Shutdown, StartupBow, MenuPeek, ConversationOpen, ConversationClose, EyeBlink, EyeGlance, EyeBlinkDouble, Breeze, WorkActivity }

internal readonly record struct ReactionFrame(ReactionPose Pose, long ElapsedMs, int DurationMs,
    double GazeX = 0, double GazeY = 0, bool AllowsGaze = false, double ArtworkProgress = 0,
    bool DirectGaze = false, string Artwork = "frozen", bool LooksAtUnread = false,
    int ArtworkCell = -1, int? PreferredIntervalMs = null)
{
    public int SamplingIntervalMs => PreferredIntervalMs ?? (AllowsGaze ? 100 : 50);
}

// Local actions select complete individually drawn cells, never transforms of
// the standing artwork. Durations also drive the shared playback boundaries.
internal static class LocalMotionCells
{
    public const int Width = 288, Height = 368, Count = 3, FootX = 144, FootY = 360;
    public const string Startup = "startup-bow", PeekLeft = "peek-left", PeekRight = "peek-right",
        TiltLeft = "head-tilt-left", TiltRight = "head-tilt-right", Close = "conversation-close";
    public const string GlanceLeft = "idle-glance-left", GlanceRight = "idle-glance-right", Breeze = "idle-breeze";
    public static IReadOnlyList<string> Keys { get; } = Array.AsReadOnly(new[] {
        Startup, PeekLeft, PeekRight, TiltLeft, TiltRight, Close, GlanceLeft, GlanceRight, Breeze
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
    public static int CountFor(string key) => StandardKeyFor(key) == Startup ? 6 : key is PeekLeft or PeekRight ? 4 : Count;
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

// All times come from the same monotonic UI clock. Input/data bookkeeping
// never wait on an animation deadline.
internal sealed class CharacterReactionState(bool customArtwork = false,
    Func<int, int, int>? nextRandom = null, Func<string, bool>? idleArtworkAvailable = null)
{
    private const int QueueLifetimeMs = 3000;
    private const int MaxPending = 4;
    private const int HoldLimitMs = 1000;
    private const int GazeIntroMs = 180;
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
    // queue, rest and interruption rules. This legacy compatibility adapter
    // resolves migrated trigger references; remaining recipes stay inline.
    private sealed record MotionDefinition(ReactionPose Pose, string? InlineArtwork = null, ReactionTimeline? InlineTimeline = null,
        ReactionTimeline? CustomTimeline = null, Aim Aim = Aim.None, bool? Visible = null,
        bool Coalesce = false, string? DirectArtwork = null, double? UnreadLookFrom = null,
        bool WhileMenuOpen = false, string? LeftArtwork = null, int? ShutdownPlaybackLimitMs = null,
        PreviewBinding[]? Preview = null, ReactionPose? PreviewAlias = null, bool RestingOnStandard = false, int? PreferredIntervalMs = null,
        MotionId? DataId = null, MotionId? CustomDataId = null, int RestAfterMs = 0, MotionTriggerId? TriggerId = null)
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
    private readonly record struct Queued(MotionDefinition Definition, long At, bool FaceLeft, bool SkipUnstartedConversationGreeting = false);
    private readonly record struct Playing(MotionDefinition Definition, ReactionTimeline Timeline, long Started, string Artwork, long? EligibleAfter = null,
        MotionRef? ResolvedMotion = null, MotionTriggerId? TriggerId = null, int? SamplingIntervalMs = null)
    {
        public ReactionPose Pose => Definition.Pose;
        public long Elapsed(long now) => Math.Max(0, now - Started);
        public bool InProtectedPhase(long now) => !Timeline.CanYieldAt(Elapsed(now));
        public bool CanYieldBetween(long from, long now) =>
            Timeline.CanYieldBetween(Elapsed(Math.Max(from, EligibleAfter ?? Started)), Elapsed(now));

        public Playing ResumeAfterHold(long duration, long now) =>
            this with { Started = Started + duration, EligibleAfter = now };
    }

    // Discrete easing: pass quickly through the in-between drawings and let the
    // held pose read. This changes the exposure, not the artwork or its anchor.
    private static ReactionTimeline DrawnGesture(int enterMs, int holdMs, int returnMs, int restMs = 0)
    {
        ReactionTimeline.Part[] drawings = [new(enterMs, false, 0, 0, 0), new(holdMs, false, 0, 0, 1),
            new(returnMs, false, 0, 0, 2)];
        return new(false, restMs == 0 ? drawings : [.. drawings, new(restMs, true, 0, 0, ShowResting: true)]);
    }

    // Two authored performances, composed by the existing event timeline.
    // Notice: questioning expression, glance toward the actual window,
    // straight head; give the questioning expression its own hold, then
    // return the eyes promptly before the hand rises.
    // Greeting: front-facing eyes and the preferred left-inclined smile with chest
    // hand, then release. Keep the meaningful holds, not additional poses.
    private const int ConversationOpenReturnStartMs = 420;
    private const int ConversationOpenReturnMs = 100;
    private const int ConversationOpenGreetingStartMs = ConversationOpenReturnStartMs + ConversationOpenReturnMs;
    private const int ConversationOpenDrawnMs = ConversationOpenGreetingStartMs + 640 + 140;
    private static readonly ReactionTimeline.Part[] ConversationNoticeMotion =
        [new(ConversationOpenReturnStartMs, false, 0, 0, 0),
         new(ConversationOpenReturnMs, false, 0, 0, 2)];
    private static readonly ReactionTimeline.Part[] ConversationGreetingMotion =
        [new(640, false, 0, 0, 1), new(140, false, 0, 0, 3)];
    private static readonly ReactionTimeline ConversationOpenTimeline = new(false,
        [.. ConversationNoticeMotion, .. ConversationGreetingMotion,
         new(500, true, 0, 0, ShowResting: true)]);


    // Read-only compatibility view: the actual data has one owner.
    private static readonly IReadOnlyDictionary<MotionId,MotionData> MotionDataRegistry = MotionCatalog.Data;

    private static MotionDefinition FromTrigger(MotionTriggerId id)
    {
        var trigger = MotionTriggerCatalog.Resolve(id);
        var data = MotionCatalog.Resolve(trigger.Motion);
        var binding = data.Preview;
        return new(trigger.CompatibilityPose, Visible:trigger.Visible, Coalesce:trigger.Coalesce,
            Preview: trigger.LegacyPreviewAlias is null && binding is not null ?
                [new(binding.Key,binding.JapaneseName,binding.Purpose,binding.FaceLeft,binding.StartMs,binding.LengthMs,binding.X,binding.Y)] : null,
            PreviewAlias:trigger.LegacyPreviewAlias, DataId:trigger.Motion.Id, TriggerId:trigger.Id);
    }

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

    // Custom packs lack neutral internal frames; declare their safe phases with the same motion.
    private static readonly IReadOnlyDictionary<ReactionPose, MotionDefinition> Motions =
        new MotionDefinition[]
        {
            FromTrigger(MotionTriggerId.RestFallback),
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
            FromTrigger(MotionTriggerId.ConversationOpened),
            FromTrigger(MotionTriggerId.ConversationClosed),
            FromTrigger(MotionTriggerId.SendAccepted),
            FromTrigger(MotionTriggerId.SendFailed),
            FromTrigger(MotionTriggerId.AssistantArrival),
            FromTrigger(MotionTriggerId.AppShutdown),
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
                var length = binding.LengthMs ?? definition.Timeline.Duration - binding.StartMs;
                if (binding.StartMs < 0 || length <= 0 || length > definition.Timeline.Duration - binding.StartMs ||
                    string.IsNullOrWhiteSpace(binding.JapaneseName) || string.IsNullOrWhiteSpace(binding.Purpose))
                    throw new InvalidOperationException($"Invalid one-shot preview metadata: {binding.Key}");
                var artwork = binding.FaceLeft ? definition.LeftArtwork ?? throw new InvalidOperationException(
                    $"Missing left artwork for {binding.Key}") : definition.Artwork;
                if (!catalog.TryAdd(binding.Key, new(binding.Key, binding.JapaneseName, binding.Purpose, artwork,
                    definition.Timeline, binding.StartMs, length, binding.X, binding.Y)))
                    throw new InvalidOperationException($"Duplicate preview key: {binding.Key}");
            }
        }
        // Existing authored writing/spell sequence remains inspection-only, never a trigger.
        var transitions = WorkActivityCells.TransitionPreview();
        catalog.Add("work-transitions", new("work-transitions", "巻物を共有する作業姿勢",
            "作成・術式を含む候補。通常稼働では自動再生しない",
            WorkActivityCells.Artwork, transitions, 0, transitions.Duration));
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, PreviewMotion>(catalog);
    }

    private static string ArtworkOf(MotionDefinition motion, bool faceLeft) =>
        faceLeft ? motion.LeftArtwork ?? motion.Artwork : motion.Artwork;

    private Playing Start(MotionDefinition motion, long now, bool faceLeft = false)
    {
        // Standard rest is a reusable MotionRef, not a redundant timeline.
        if (!customArtwork && motion.RestingOnStandard)
        {
            var rest = MotionCatalog.Resolve(new(MotionId.Rest));
            return new(motion, rest.Timeline, now, rest.Artwork, ResolvedMotion:new(MotionId.Rest),
                TriggerId:motion.TriggerId, SamplingIntervalMs:motion.SamplingInterval(customArtwork));
        }
        var selectedId = customArtwork ? motion.CustomDataId ?? motion.DataId : motion.DataId;
        var timeline = customArtwork ? motion.CustomData?.Timeline ?? motion.CustomTimeline ?? motion.Timeline : motion.Timeline;
        var art = customArtwork ? motion.CustomData?.Artwork ?? ArtworkOf(motion,faceLeft) : ArtworkOf(motion,faceLeft);
        MotionRef? resolved = selectedId is MotionId id ? new MotionRef(id) : null;
        return new(motion,timeline.WithRest(motion.RestAfterMs),now,art,ResolvedMotion:resolved,
            TriggerId:motion.TriggerId,SamplingIntervalMs:motion.SamplingInterval(customArtwork));
    }

    private static MotionDefinition TriggerDefinition(MotionTriggerId id)
    {
        var trigger = MotionTriggerCatalog.Resolve(id);
        var definition = Motions[trigger.CompatibilityPose];
        return definition.TriggerId == id ? definition :
            throw new InvalidOperationException("Activation adapter does not match its trigger.");
    }

    private Playing Start(ReactionPose pose, long now) => Start(Motions[pose], now);
    private Playing Start(MotionTriggerId id, long now) => Start(TriggerDefinition(id), now);

    // The selector owns frequencies and recent selections, not artwork or playback.
    private readonly IdleReactionSelection _idleSelection = new(nextRandom ?? Random.Shared.Next);
    private Playing? _idleGesture;
    private long? _idleYieldRequestedAt;
    private long _panelInputUntil;
    private bool _panelInputHeld;
    private ReactionPose? _idleContext;
    private readonly WorkActivityPlayback _workPlayback = new();
    private string? _readerOperation, _playedReaderOperation;
    private long _readerObservedAt, _readerExpiresAt, _readerEndedAt = long.MinValue / 2;
    private bool _readerDirectCursor;

    // The source has already checked the local actor, session, actual operation,
    // authority and visible thread. A continuous fresh observation is still
    // needed; an individual request never queues a future visual response.
    public void ObserveReaderActivity(string? operation, long expiresAt, long now, bool directCursor = false)
    {
        _readerDirectCursor = directCursor;
        if (_stopped || IsClosing || operation is null || expiresAt <= now)
        {
            _readerOperation = null;
            _readerExpiresAt = 0;
            return;
        }
        if (_readerOperation != operation || now >= _readerExpiresAt || now < _readerObservedAt)
            _readerObservedAt = now;
        _readerOperation = operation;
        _readerExpiresAt = expiresAt;
    }

    private bool ReaderCurrent(long now) => _readerOperation is not null &&
        now >= _readerObservedAt && now < _readerExpiresAt;
    private bool ReaderQuiet(long now, bool allowIdle, int eligible) =>
        allowIdle && !customArtwork && _startupObserved && eligible < 0 &&
        !_menuOpen && !_panelInputHeld && now >= _panelInputUntil && !_readerDirectCursor && !_unread &&
        !(WaitingForReply && _windowMoved is long moved && now - moved < WindowGazeHoldMs + GazeIntroMs);
    private bool ReaderArtworkAvailable() => !customArtwork && idleArtworkAvailable?.Invoke(WorkActivityCells.Artwork) == true;
    private void EndWork(long now)
    {
        if (!_workPlayback.Active) return;
        _workPlayback.Cancel();
        _readerEndedAt = now;
    }

    public void ObservePanelInput(long nowMs) => _panelInputUntil = nowMs + PanelInputGraceMs;
    public void ObservePanelInputHeld(bool active) => _panelInputHeld = active;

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
        var entry = (visible, mascotClick) switch
        {
            (true, true) => Motions[ReactionPose.ConversationOpen],
            (false, true) => Motions[ReactionPose.ConversationClose],
            (true, false) => TriggerDefinition(MotionTriggerId.ConversationOpened),
            _ => TriggerDefinition(MotionTriggerId.ConversationClosed)
        };
        var pose = entry.Pose;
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
        Request(entry, nowMs, faceLeft: conversationOffsetX < 0);
    }

    public void SendAccepted(string requestId, long nowMs)
    {
        if (_stopped || !_accepted.Add(requestId)) return;
        _awaitingReplies.Add(requestId);
        Request(MotionTriggerId.SendAccepted, nowMs);
    }

    public void Receive(IReadOnlyList<ChatMessage> newAssistantRows, long nowMs)
    {
        if (_stopped || newAssistantRows.Count == 0) return;
        foreach (var row in newAssistantRows)
            if (row.InReplyTo is not null)
                _awaitingReplies.Remove(row.InReplyTo);
        Request(MotionTriggerId.AssistantArrival, nowMs);
    }

    public void Fail(long nowMs) => Request(MotionTriggerId.SendFailed, nowMs);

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
        if (_suspension == Suspension.None)
        {
            EndWork(nowMs);
            _idleSelection.Leave();
            EndIdleGesture(nowMs);
            Advance(nowMs, allowIdle: false);
            _suspendedAt = nowMs;
            var active = _finite ?? _background;
            if (next == Suspension.Hold && active is { } protectedMotion && protectedMotion.InProtectedPhase(nowMs))
                _heldFrame = Frame(protectedMotion, nowMs, _finite is null);
            else if (_finite is null)
                _background = null;
        }

        if (next == Suspension.Drag)
        {
            _finite = _background = null;
            _heldFrame = null;
            _pending.Clear();
        }
        else if (next == Suspension.None)
        {
            var duration = nowMs - _suspendedAt;
            var resume = _suspension == Suspension.Hold && duration <= HoldLimitMs && _heldFrame.HasValue;
            _finite = resume && _finite is { } finite ? finite.ResumeAfterHold(duration, nowMs) : null;
            _background = resume && _background is { } background ? background.ResumeAfterHold(duration, nowMs) : null;
            _heldFrame = null;
        }
        _cursor = null;
        _windowMoved = null;
        _suspension = next;
        Advance(nowMs);
    }

    public void BeginShutdown(long nowMs, bool animate)
    {
        if (IsClosing || _stopped) return;
        EndWork(nowMs);
        _closingAt = nowMs;
        _idleSelection.Leave();
        _pending.Clear();
        if (_suspension != Suspension.None) _finite = _background = null;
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
        ClearVisuals();
        _awaitingReplies.Clear();
        _accepted.Clear();
        _unread = false;
        if (IsClosing) ShutdownReady = true;
    }

    private void ClearVisuals(long? nowMs = null)
    {
        EndWork(nowMs ?? _readerObservedAt);
        _readerOperation = null;
        _readerExpiresAt = 0;
        _idleSelection.Leave();
        if (nowMs is long time) EndIdleGesture(time);
        else _idleGesture = null;
        _pending.Clear();
        _finite = _background = null;
        _heldFrame = null;
        _cursor = null;
        _windowMoved = null;
    }

    public void ObserveCursor((double X, double Y)? direction)
    {
        if (_stopped || IsClosing) return;
        _cursor = direction is { } target ? Normalize(target.X, target.Y) : null;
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

    public ReactionFrame Sample(long nowMs)
    {
        Advance(nowMs);
        if (!_enabled || _stopped || ShutdownReady)
            return Frame(Start(MotionTriggerId.RestFallback, nowMs), nowMs, false);
        if (_suspension != Suspension.None)
            return _heldFrame ?? Frame(Start(MotionTriggerId.RestFallback, nowMs), nowMs, false);

        if (_finite is { } finite)
            return Frame(finite, nowMs, false);
        if (_workPlayback.Active)
            return _workPlayback.Frame(nowMs);
        if (_idleGesture is { } gesture)
            return Frame(gesture, nowMs, false);
        return Frame(_background ?? Start(ReactionPose.Idle, nowMs), nowMs, true);
    }

    private ReactionFrame Frame(Playing play, long now, bool background)
    {
        var span = play.Timeline;
        var elapsed = play.Elapsed(now);
        var phase = span.PhaseTime(elapsed);
        var definition = play.Definition;
        var interval = play.SamplingIntervalMs;
        if (span.ShowsResting(elapsed))
            return new(ReactionPose.Still, phase, span.Duration, PreferredIntervalMs: interval);
        var aim = definition.Aim;
        var gaze = aim switch
        {
            Aim.Cursor => CursorDirection(elapsed),
            Aim.Wait => WaitingDirection(elapsed),
            _ => (0.0, 0.0)
        };
        var progress = span.Progress(elapsed);
        var direct = aim == Aim.Cursor && _lastLookDirect;
        return new(play.Pose, phase, span.Duration, gaze.Item1, gaze.Item2,
            background && !_menuOpen, progress, direct,
            direct ? definition.DirectArtwork ?? play.Artwork : play.Artwork,
            definition.UnreadLookFrom is double from && progress >= from && progress < 1, span.Cell(elapsed), interval);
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
        if (WaitingForReply) return ReactionPose.Thinking;
        return _unread ? ReactionPose.Unread : ReactionPose.Idle;
    }

    private void Request(ReactionPose pose, long nowMs, bool faceLeft = false) =>
        Request(Motions[pose], nowMs, faceLeft);

    private void Request(MotionTriggerId id, long nowMs, bool faceLeft = false) =>
        Request(TriggerDefinition(id), nowMs, faceLeft);

    private void Request(MotionDefinition spec, long nowMs, bool faceLeft = false)
    {
        if (!_enabled || _stopped || IsClosing) return;
        Prune(nowMs);
        var pose = spec.Pose;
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

    private void Advance(long nowMs, bool allowIdle = true)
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
            // Existing intentional input and finite event priorities must not
            // queue behind a new optional prop. End immediately on these
            // boundaries; expiry alone takes the authored storage route.
            if (!ReaderQuiet(nowMs, allowIdle, eligible) || !ReaderArtworkAvailable())
                EndWork(nowMs);
            else
            {
                _workPlayback.Advance(nowMs, ReaderCurrent(nowMs), false);
                if (_workPlayback.Active) return;
                _readerEndedAt = nowMs;
            }
        }
        if (_finite is { } current && current.Elapsed(nowMs) < current.Timeline.Duration)
        {
            // For this one explicit close, finish the head/eye return but do
            // not begin a new chest greeting towards an already closed window.
            // No general yield boundary is added: earlier queued events,
            // unrelated gestures, custom packs and already-started greetings
            // retain their existing protected playback and queue order.
            var closeBeforeGreeting = eligible >= 0 &&
                _pending[eligible].SkipUnstartedConversationGreeting && !_visible &&
                current.Pose == ReactionPose.ConversationOpen;
            // A closed window no longer warrants the long questioning hold.
            // Advance only this still-eligible explicit close to the existing
            // standing return pose, giving it its full 100ms. No new general
            // yield point, no head/chest snap, and no queue reorder.
            if (closeBeforeGreeting && current.Elapsed(nowMs) < ConversationOpenReturnStartMs)
            {
                current = current with { Started = nowMs - ConversationOpenReturnStartMs };
                _finite = current;
            }
            var skipUnstartedGreeting = closeBeforeGreeting &&
                current.Elapsed(nowMs) >= ConversationOpenGreetingStartMs;
            var yieldForEvent = eligible >= 0 &&
                (current.CanYieldBetween(_pending[eligible].At, nowMs) || skipUnstartedGreeting);
            if (!yieldForEvent) return;
        }
        _finite = null;

        var demand = Demand(nowMs);
        if (demand != _wanted)
        {
            _wanted = demand;
            _wantedSince = nowMs;
        }
        var readerEligible = ReaderQuiet(nowMs, allowIdle, eligible) && ReaderCurrent(nowMs) &&
            nowMs - _readerObservedAt >= 1000 && nowMs - _readerEndedAt >= 10000 &&
            _readerOperation != _playedReaderOperation && ReaderArtworkAvailable();
        var idleEligible = !readerEligible && allowIdle && !customArtwork && _startupObserved
            && eligible < 0 && demand is ReactionPose.Idle or ReactionPose.Unread
            && !_panelInputHeld && nowMs >= _panelInputUntil;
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
        }

        if (eligible >= 0)
        {
            var leading = _pending[eligible];
            if (!CanLeaveBackground(leading.At, nowMs)) return;
            _pending.RemoveAt(eligible);
            _finite = Start(leading.Definition, nowMs, leading.FaceLeft);
            _background = null;
        }
        else if (readerEligible && CanLeaveBackground(_readerObservedAt, nowMs) && ReaderCurrent(nowMs))
        {
            _playedReaderOperation = _readerOperation;
            _idleSelection.Leave();
            _workPlayback.Start(nowMs);
            _background = null;
        }
        else if (_background is null ||
            _background.Value.Pose != demand && CanLeaveBackground(_wantedSince, nowMs))
            _background = Start(demand, nowMs);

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
        _finite = Start(MotionTriggerId.AppShutdown, nowMs);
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
