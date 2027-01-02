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

    internal bool IsPhaseBoundary(int at)
    {
        if (at == 0) return true;
        int boundary = 0;
        foreach (var part in parts)
        {
            boundary += part.Ms;
            if (boundary == at) return true;
            if (boundary > at) return false;
        }
        return false;
    }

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
    Func<int, int, int>? nextRandom = null, Func<string, bool>? idleArtworkAvailable = null,
    IContextualInference? contextualInference = null, int contextualInferenceBudgetMs = ContextualInferenceBoundary.DefaultBudgetMs,
    ContextualLocalSelectionMode localSelectionMode = ContextualLocalSelectionMode.Legacy,
    ContextualInferencePurpose inferencePurpose = ContextualInferencePurpose.DirectChoice)
{
    // Fixed comparison candidate: the ordinary desktop entry uses the local
    // history-relative policy. The constructor remains an explicit legacy
    // control and custom packs still follow the existing compatibility path.
    internal static CharacterReactionState CreateDesktopRuntime(bool customArtwork,
        Func<string,bool> idleArtworkAvailable, Func<int,int,int>? nextRandom = null) =>
        new(customArtwork, nextRandom, idleArtworkAvailable, localSelectionMode:ContextualLocalSelectionMode.HistoryRelativeExpanded);

    private const int QueueLifetimeMs = 3000;
    private const int MaxPending = 4;
    private const int HoldLimitMs = 1000;
    private static int GazeIntroMs => MotionCatalog.DynamicLook.IntroMs;
    private const int PanelInputGraceMs = 350;
    private static int WindowGazeHoldMs => MotionTriggerCatalog.Resolve(MotionTriggerId.WindowLook).WindowHoldMs!.Value;
    // Legacy renderer/pack API reads the same catalog clock.
    internal static int UnreadCycleMs => MotionCatalog.UnreadCycleMs;
    internal const string EyeBlinkArtwork = MotionCatalog.EyeBlinkArtwork, UnreadBlinkArtwork = MotionCatalog.UnreadBlinkArtwork;
    private const int ClosingWaitMs = 800;
    internal const int ClosingDeadlineMs = 1600;

    private enum Suspension { None, Hold, Drag }
    private readonly record struct ResolvedHandoff(MotionRef Source, int TrimMs, int YieldMs);
    private readonly record struct Queued(ResolvedActivation Activation, long At, bool FaceLeft, ResolvedHandoff? EarlyHandoff = null);
    private readonly record struct Playing(ResolvedActivation Activation, ReactionTimeline Timeline, long Started, string Artwork, MotionRef ResolvedMotion, long? EligibleAfter = null,
        int? SamplingIntervalMs = null, WaitingGazeProfile? WaitingGaze = null)
    {
        public ReactionPose Pose => Activation.Pose;
        public MotionTriggerId TriggerId => Activation.TriggerId;
        public long Elapsed(long now) => Math.Max(0, now - Started);
        public bool InProtectedPhase(long now) => !Timeline.CanYieldAt(Elapsed(now));
        public bool CanYieldBetween(long from, long now) =>
            Timeline.CanYieldBetween(Elapsed(Math.Max(from, EligibleAfter ?? Started)), Elapsed(now));

        public Playing ResumeAfterHold(long duration, long now) =>
            this with { Started = Started + duration, EligibleAfter = now };
    }

    internal static readonly IReadOnlyDictionary<string, PreviewMotion> PreviewMotions = BuildPreviewCatalog();

    private static IReadOnlyDictionary<string, PreviewMotion> BuildPreviewCatalog()
    {
        var catalog = new Dictionary<string, PreviewMotion>(StringComparer.Ordinal);
        MotionActivationCatalog.ValidateAll();
        void Add(MotionData data,MotionPreviewBinding binding,ReactionTimeline timeline,int? lengthOverride=null)
        {
            var length=binding.LengthMs??lengthOverride??timeline.Duration-binding.StartMs;
            if(binding.StartMs<0 || length<=0 || length>timeline.Duration-binding.StartMs ||
                string.IsNullOrWhiteSpace(binding.JapaneseName)||string.IsNullOrWhiteSpace(binding.Purpose)||
                (binding.FaceLeft && data.LeftArtwork is null))
                throw new InvalidOperationException($"Invalid preview metadata: {binding.Key}");
            if(!catalog.TryAdd(binding.Key,new(binding.Key,binding.JapaneseName,binding.Purpose,
                data.ArtworkFor(binding.FaceLeft),timeline,binding.StartMs,length,binding.X,binding.Y)))
                throw new InvalidOperationException($"Duplicate preview key: {binding.Key}");
        }
        foreach(var activation in MotionActivationCatalog.Canonical.Values)
            foreach(var binding in activation.Bindings)
                Add(activation.Data,binding,activation.Timeline,
                    activation.Trigger.LegacyPreviewIncludesRest?activation.Data.Timeline.Duration-binding.StartMs:null);
        foreach(var data in MotionCatalog.Data.Values.Where(d=>d.InspectionOnly))
            foreach(var binding in data.PreviewBindings) Add(data,binding,data.Timeline);
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, PreviewMotion>(catalog);
    }

    private Playing Start(ResolvedActivation motion, long now, bool faceLeft = false)
    {
        // Standard rest is a reusable MotionRef, not a redundant timeline.
        if (!customArtwork && motion.StandardRuntimeMotion is MotionRef standardRuntime)
        {
            var rest = MotionCatalog.Resolve(standardRuntime);
            return new(motion, rest.Timeline, now, rest.Artwork, ResolvedMotion:standardRuntime,
                SamplingIntervalMs:motion.SamplingInterval(customArtwork));
        }
        var selected = customArtwork ? motion.Trigger.CustomMotion ?? motion.Trigger.Motion : motion.Trigger.Motion;
        var timeline = customArtwork ? motion.ProjectedCustomTimeline ?? motion.CustomData?.Timeline ?? motion.Timeline : motion.Timeline;
        var art = customArtwork ? motion.CustomData?.ArtworkFor(faceLeft) ?? motion.Data.ArtworkFor(faceLeft) : motion.Data.ArtworkFor(faceLeft);
        return new(motion,timeline.WithRest(motion.RestAfterMs),now,art,ResolvedMotion:selected,
            SamplingIntervalMs:motion.SamplingInterval(customArtwork),
            WaitingGaze:MotionCatalog.Resolve(selected).WaitingGaze);
    }

    private Playing Start(ReactionPose pose,long now) => Start(MotionActivationCatalog.Canonical[pose],now);
    private Playing Start(MotionTriggerId id,long now) => Start(MotionActivationCatalog.Resolve(id),now);

    // The selector owns frequencies and recent selections, not artwork or playback.
    private readonly IdleReactionSelection _idleSelection = new(nextRandom ?? Random.Shared.Next, contextualInference, contextualInferenceBudgetMs, localSelectionMode, inferencePurpose);
    internal bool ContextualInferenceCompleted => _idleSelection.ContextualInferenceCompleted;
    private readonly ContextualObservation _contextualObservation = new();
    private readonly ContextualActionHistory _recentActions = new();
    internal ContextualEvidence CurrentContextualEvidence(long now) => _enabled && !_stopped && !IsClosing
        ? _contextualObservation.Snapshot(now) : ContextualEvidence.Empty;

    // Read-only background evidence. The real idle admission and playback
    // stay in their existing paths; this cannot start a forced action.
    public void ObserveAssistantContext(AssistantContextLease? lease, long now) =>
        _idleSelection.ObserveAssistantContext(_enabled && !_stopped && !IsClosing ? lease : null, now);

    public void ObserveHeldAssistantBackground(AssistantContextHeldBackground? held, long now) =>
        _idleSelection.ObserveHeldAssistantBackground(_enabled && !_stopped && !IsClosing ? held : null, now);
    internal AssistantContextHeldBackground? LastConsumedAssistantBackground => _idleSelection.LastConsumedAssistantBackground;

    public void ObserveHistoryMovement(long inputAt, long committedAt, double signedUnits)
    {
        if (_enabled && !_stopped && !IsClosing && _suspension == Suspension.None)
            _contextualObservation.ObserveMovement(inputAt, committedAt, signedUnits);
    }

    public void ResetHistoryMovement() => _contextualObservation.ResetMovement();

    public void ObserveAwaitingReplies(int? count, long requestedAt, long receivedAt)
    {
        if (_enabled && !_stopped && !IsClosing)
            _contextualObservation.ObserveAwaiting(count, requestedAt, receivedAt);
    }
    private Playing? _idleGesture;
    private long? _idleYieldRequestedAt;
    private long _panelInputUntil;
    private bool _panelInputHeld;
    private ReactionPose? _idleContext;
    private readonly WorkActivityPlayback _workPlayback = new();
    private static ReaderPlaybackPolicy ReaderPolicy => MotionTriggerCatalog.Resolve(MotionTriggerId.ReaderObserved).Reader!;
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
    private bool ReaderArtworkAvailable() => !customArtwork && idleArtworkAvailable?.Invoke(MotionCatalog.Resolve(MotionTriggerCatalog.Resolve(MotionTriggerId.ReaderObserved).Motion).Artwork) == true;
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
    private MotionTriggerId _lookTrigger = MotionTriggerId.WindowLook;
    private bool LastLookDirect => MotionTriggerCatalog.Resolve(_lookTrigger).LookTarget==LookTargetKind.Cursor;
    private long _suspendedAt;
    private ReactionFrame? _heldFrame;
    private Suspension _suspension;
    private bool _enabled = true, _stopped;
    private long? _closingAt;
    private bool _farewellStarted;

    public bool WaitingForReply => _awaitingReplies.Count > 0;
    public bool ShutdownReady { get; private set; }
    public bool IsClosing => _closingAt.HasValue;

    internal static bool ShowsUnreadGlance(double progress) => progress >= MotionCatalog.UnreadGlanceStart && progress < 1;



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
        Request(MotionTriggerId.InitialReady, nowMs);
    }

    public void ObserveMenu(bool open, double menuOffsetX, long nowMs)
    {
        if (_stopped || IsClosing || _menuOpen == open) return;
        _menuOpen = open;
        if (open)
        {
            // Zero (centered or unavailable) chooses left consistently.
            Request(MotionTriggerId.MenuOpened, nowMs, faceLeft: !(menuOffsetX < 0));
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
            (true, true) => MotionActivationCatalog.Resolve(MotionTriggerId.MascotConversationOpened),
            (false, true) => MotionActivationCatalog.Resolve(MotionTriggerId.MascotConversationClosed),
            (true, false) => MotionActivationCatalog.Resolve(MotionTriggerId.ConversationOpened),
            _ => MotionActivationCatalog.Resolve(MotionTriggerId.ConversationClosed)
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
        var answered = false;
        foreach (var row in newAssistantRows)
            if (row.InReplyTo is not null)
            {
                _awaitingReplies.Remove(row.InReplyTo);
                answered = true;
            }
        // A newly confirmed reply invalidates the authoritative count. Do
        // not infer it by subtracting from a stale value or count a proactive message.
        if (answered) _contextualObservation.InvalidateAwaitingAfterReply(nowMs);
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
            ResetHistoryMovement();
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
        _idleSelection.ObserveAssistantContext(null, nowMs);
        _contextualObservation.Reset(nowMs);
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
        _contextualObservation.Reset(nowMs ?? 0);
        _idleSelection.ObserveAssistantContext(null, nowMs ?? 0);
        _recentActions.Clear();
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
        var definition = play.Activation;
        var interval = play.SamplingIntervalMs;
        if (span.ShowsResting(elapsed))
            return new(ReactionPose.Still, phase, span.Duration, PreferredIntervalMs: interval);
        var aim = definition.Aim;
        var gaze = aim switch
        {
            MotionAim.Cursor => CursorDirection(elapsed),
            MotionAim.Wait => WaitingDirection(elapsed,play.WaitingGaze!.Value),
            _ => (0.0, 0.0)
        };
        var progress = span.Progress(elapsed);
        var direct = aim == MotionAim.Cursor && LastLookDirect;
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
        var fromY = !LastLookDirect && WaitingForReply ? -1 : 0;
        return (x * t, y * t + fromY * (1 - t));
    }

    private static (double X, double Y) WaitingDirection(long elapsed, WaitingGazeProfile profile)
    {
        var phase = elapsed % profile.CycleMs;
        var sinceRest = phase - profile.RestMs;
        var aside = sinceRest >= 0 && sinceRest < profile.MotionMs
            ? .28 * Math.Sin(Math.PI * sinceRest / profile.MotionMs) : 0;
        return (elapsed / profile.CycleMs % 2 == 0 ? aside : -aside, -1);
    }

    private ReactionPose Demand(long nowMs)
    {
        if (_menuOpen) return ReactionPose.Still;
        if (_cursor is { } cursor)
        {
            _lastLookTarget = cursor;
            _lookTrigger = MotionTriggerId.CursorLook;
            return ReactionPose.Look;
        }
        if (WaitingForReply && _windowMoved is long moved && nowMs - moved < WindowGazeHoldMs + GazeIntroMs)
        {
            var fade = 1 - Math.Clamp((double)(nowMs - moved - WindowGazeHoldMs) / GazeIntroMs, 0, 1);
            _lastLookTarget = (_windowTarget.X * fade, _windowTarget.Y * fade - (1 - fade));
            _lookTrigger = MotionTriggerId.WindowLook;
            return ReactionPose.Look;
        }
        if (WaitingForReply) return ReactionPose.Thinking;
        return _unread ? ReactionPose.Unread : ReactionPose.Idle;
    }

    private void Request(MotionTriggerId id, long nowMs, bool faceLeft = false) =>
        Request(MotionActivationCatalog.Resolve(id), nowMs, faceLeft);

    private void Request(ResolvedActivation spec, long nowMs, bool faceLeft = false)
    {
        if (!_enabled || _stopped || IsClosing) return;
        Prune(nowMs);
        var pose = spec.Pose;
        if (spec.Coalesce && _pending.Any(item => item.Activation.Pose == pose)) return;
        if (_pending.Count >= MaxPending)
        {
            var greeting = _pending.FindIndex(item => item.Activation.Visible.HasValue);
            if (greeting < 0) return;
            _pending.RemoveAt(greeting);
        }
        // Remember the stage at the actual explicit close observation, not
        // its timestamp recalculated after later input holds. Only a not-yet
        // started standard M124 greeting may be omitted. A reopened window
        // removes this queued close through the existing visibility pruning.
        var observedAt = _suspension == Suspension.Hold ? _suspendedAt : nowMs;
        ResolvedHandoff? earlyHandoff = null;
        if (!customArtwork && spec.Trigger.EarlyHandoff is { } rule &&
            _finite is { } opening && opening.ResolvedMotion == rule.YieldAt.Motion &&
            opening.Elapsed(observedAt) < MotionCatalog.ResolveMarker(rule.YieldAt))
            earlyHandoff = new(rule.YieldAt.Motion, MotionCatalog.ResolveMarker(rule.TrimTo), MotionCatalog.ResolveMarker(rule.YieldAt));
        _pending.Add(new Queued(spec, nowMs, faceLeft, earlyHandoff));
        Advance(nowMs);
    }

    private void Prune(long nowMs) => _pending.RemoveAll(item =>
        (item.Activation.WhileMenuOpen ? !_menuOpen : nowMs - item.At >= QueueLifetimeMs) ||
        item.Activation.Visible is bool desired && desired != _visible);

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
        var eligible = _pending.FindIndex(item => item.Activation.WhileMenuOpen == _menuOpen);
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
            var requestedHandoff = eligible >= 0 ? _pending[eligible].EarlyHandoff : null;
            var skipUnstartedGreeting = false;
            if (requestedHandoff is { } handoff && !_visible && current.ResolvedMotion == handoff.Source)
            {
                // Preserve the full authored eye return (or its remainder),
                // without introducing a general yield point or reordering.
                if (current.Elapsed(nowMs) < handoff.TrimMs)
                {
                    current = current with { Started = nowMs - handoff.TrimMs };
                    _finite = current;
                }
                skipUnstartedGreeting = current.Elapsed(nowMs) >= handoff.YieldMs;
            }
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
            nowMs - _readerObservedAt >= ReaderPolicy.StableMs && nowMs - _readerEndedAt >= ReaderPolicy.CooldownMs &&
            _readerOperation != _playedReaderOperation && ReaderArtworkAvailable();
        var admission = ContextualAdmissionPlan.Resolve(demand, eligible >= 0, readerEligible,
            allowIdle && !customArtwork && _startupObserved && !_panelInputHeld && nowMs >= _panelInputUntil);
        var idleEligible = admission.AllowsOptional;
        if (!idleEligible || _idleContext != demand)
        {
            _idleSelection.Leave();
            _idleYieldRequestedAt ??= _idleGesture.HasValue ? nowMs : null;
        }
        _idleContext = idleEligible ? admission.Background : null;
        if (_idleGesture is { } gesture)
        {
            if (gesture.Elapsed(nowMs) < gesture.Timeline.Duration &&
                (_idleYieldRequestedAt is not long requested || !gesture.CanYieldBetween(requested, nowMs)))
                return;
            EndIdleGesture(nowMs);
        }

        if (admission.Kind == ContextualAdmissionKind.RequiredEvent)
        {
            var leading = _pending[eligible];
            if (!CanLeaveBackground(leading.At, nowMs)) return;
            _pending.RemoveAt(eligible);
            _finite = Start(leading.Activation, nowMs, leading.FaceLeft);
            _recentActions.Started(leading.Activation.TriggerId, nowMs);
            _background = null;
        }
        else if (admission.Kind == ContextualAdmissionKind.ObservedReader && CanLeaveBackground(_readerObservedAt, nowMs) && ReaderCurrent(nowMs))
        {
            _playedReaderOperation = _readerOperation;
            _idleSelection.Leave();
            _workPlayback.Start(MotionTriggerId.ReaderObserved,_readerOperation!,nowMs);
            _recentActions.Started(MotionTriggerId.ReaderObserved, nowMs);
            _background = null;
        }
        else if (_background is null ||
            _background.Value.Pose != admission.Background && CanLeaveBackground(_wantedSince, nowMs))
        {
            _background = admission.Background==ReactionPose.Look ? Start(_lookTrigger,nowMs) : Start(admission.Background,nowMs);
            _recentActions.Started(_background.Value.TriggerId, nowMs);
        }
        // Direct/passive target changes are inputs to the same running motion.
        // Preserve Started and the protected intro instead of restarting it.
        else if (admission.Background==ReactionPose.Look && _background is { Pose:ReactionPose.Look } look &&
            look.TriggerId!=_lookTrigger)
            _background=look with { Activation=MotionActivationCatalog.Resolve(_lookTrigger) };

        if (!idleEligible || _finite is not null || _background is not { } background || background.Pose != admission.Background)
            return;

        // The existing unread cycle continues underneath the eyelids. Wait for
        // a full front-facing interval without rescheduling its glance.
        var unread = admission.Kind == ContextualAdmissionKind.UnreadIdle;
        var canStart = !unread || background.Timeline.PhaseTime(background.Elapsed(nowMs)) <=
            MotionCatalog.UnreadFrontMs - MotionCatalog.Resolve(MotionTriggerCatalog.Resolve(MotionTriggerId.UnreadBlink).Motion).Timeline.Duration;
        if (_idleSelection.Choose(nowMs, IsAvailable, unread, canStart,
            CurrentContextualEvidence(nowMs), _recentActions) is { } choice)
        {
            _idleGesture = Start(MotionActivationCatalog.Resolve(choice.Trigger), nowMs, choice.FaceLeft);
            _recentActions.Started(choice.Trigger, nowMs);
        }

        string SelectedArtwork(IdleReactionSelection.Candidate choice) =>
            MotionActivationCatalog.Resolve(choice.Trigger).Data.ArtworkFor(choice.FaceLeft);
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
              Math.Min(current.Timeline.Duration, current.Activation.ShutdownPlaybackLimitMs ?? int.MaxValue)) ||
             !CanLeaveBackground(requested, nowMs)))
            return;

        _background = null;
        _finite = Start(MotionTriggerId.AppShutdown, nowMs);
        _farewellStarted = true;
    }
}

// One draw from the currently playable ordinary slots per quiet interval.
// An event cannot queue or resume an ordinary idle gesture.
internal sealed class IdleReactionSelection(Func<int, int, int> next, IContextualInference? contextualInference = null,
    int contextualInferenceBudgetMs = ContextualInferenceBoundary.DefaultBudgetMs,
    ContextualLocalSelectionMode localSelectionMode = ContextualLocalSelectionMode.Legacy,
    ContextualInferencePurpose inferencePurpose = ContextualInferencePurpose.DirectChoice)
{
    internal readonly record struct Candidate(MotionTriggerId Trigger, int Weight, ContextualMotionFamily Family, bool FaceLeft = false,
        bool HasCooldown = false)
    {
        internal ReactionPose Pose => MotionTriggerCatalog.Resolve(Trigger).CompatibilityPose;
    }
    private readonly ContextualLocalSelectionMode _localSelectionMode = Enum.IsDefined(localSelectionMode) ? localSelectionMode :
        throw new ArgumentOutOfRangeException(nameof(localSelectionMode));
    private readonly ContextualInferencePurpose _inferencePurpose = Enum.IsDefined(inferencePurpose) ? inferencePurpose :
        throw new ArgumentOutOfRangeException(nameof(inferencePurpose));
    private long? _due;
    private readonly Dictionary<Candidate, long> _lastEndByCandidate = [];
    private long? _lastNonBasicEnd;
    private Candidate? _playing;
    private long _version;
    private readonly ContextualInferenceBoundary? _inference = contextualInferenceBudgetMs is < 1 or > ContextualInferenceBoundary.MaximumBudgetMs
        ? throw new ArgumentOutOfRangeException(nameof(contextualInferenceBudgetMs))
        : contextualInference is null ? null : new(contextualInference, contextualInferenceBudgetMs, inferencePurpose);
    private sealed record Pending(long Version, long ValidUntil, bool Unread, Candidate? Fallback, Candidate[] Options, ContextualEvidence Evidence, IReadOnlyList<ContextualRecentAction> RecentActions);
    private AssistantContextLease? _assistantLease;
    private AssistantContextHeldBackground? _assistantHeld;
    private AssistantIntervalProfile? _assistantProfile;
    internal AssistantIntervalProfile? BackgroundProfile => _assistantProfile;
    internal AssistantContextHeldBackground? LastConsumedAssistantBackground { get; private set; }
    internal void ObserveAssistantContext(AssistantContextLease? lease, long now)
    {
        if (_inference is not null || _localSelectionMode != ContextualLocalSelectionMode.HistoryRelativeExpanded ||
            lease is null || now < 0 || now >= lease.ExpiresAtMs)
            lease = null;
        if (_assistantHeld is not null || !ReferenceEquals(_assistantLease, lease))
        { _assistantHeld = null; _assistantLease = lease; _assistantProfile = null; LastConsumedAssistantBackground=null; }
    }

    internal void ObserveHeldAssistantBackground(AssistantContextHeldBackground? held, long now)
    {
        if (_inference is not null || _localSelectionMode != ContextualLocalSelectionMode.HistoryRelativeExpanded || now < 0)
            held = null;
        if (_assistantLease is not null || !ReferenceEquals(_assistantHeld, held))
        { _assistantLease = null; _assistantHeld = held; _assistantProfile = null; LastConsumedAssistantBackground=null; }
    }

    private Pending? _pending;
    internal bool ContextualInferenceCompleted => _inference?.HasCompletedInference == true;

    private void DiscardOffer()
    {
        _pending = null;
        _inference?.Discard();
    }

    public void Leave()
    {
        _due = null;
        DiscardOffer();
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

    public Candidate? Choose(long now, Func<Candidate, bool> available, bool unread = false, bool canStart = true, ContextualEvidence? evidence = null, ContextualActionHistory? history = null)
    {
        if (_playing.HasValue) return null;
        _due ??= now + next(MotionIdleCatalog.QuietMinMs, MotionIdleCatalog.QuietMaxExclusiveMs);
        if (now < _due.Value || !canStart)
        {
            if (_pending is not null) return Finish(now, null);
            return null;
        }

        if (_inference is null)
        {
            // Legacy remains the approved default including exact draw order.
            // The explicit comparison mode can rank admitted alternatives.
            var chosen = unread
                ? next(0, MotionIdleCatalog.UnreadTotalWeight) < MotionIdleCatalog.Unread.Weight && available(MotionIdleCatalog.Unread) ? MotionIdleCatalog.Unread : (Candidate?)null
                : DrawNormal(EligibleNormal(now, available), _localSelectionMode != ContextualLocalSelectionMode.Legacy ? history?.Snapshot(now) : null, now, useBackground: true);
            return Finish(now, chosen);
        }

        var currentEvidence = evidence ?? ContextualEvidence.Empty;
        var recent = history?.Snapshot(now) ?? [];
        Candidate[] options = unread
            ? (available(MotionIdleCatalog.Unread) ? [MotionIdleCatalog.Unread] : [])
            : EligibleNormal(now, available);
        if (_pending is { } pending)
        {
            // No stale choice or redraw after a changed context, asset set,
            // cooldown, or expired evidence. Start a fresh quiet interval.
            if (pending.Unread != unread || now >= pending.ValidUntil || pending.Evidence != currentEvidence || !pending.Options.SequenceEqual(options) ||
                !pending.RecentActions.SequenceEqual(recent))
                return Finish(now, null);
        }
        else
        {
            // Draw once. Model failure must not change the random baseline
            // and model latency must not repeatedly consume random draws.
            var fallback = unread
                ? next(0, MotionIdleCatalog.UnreadTotalWeight) < MotionIdleCatalog.Unread.Weight && options.Length != 0 ? options[0] : (Candidate?)null
                : DrawNormal(options, recent, now, useBackground: false);
            // D1 ranks a real locally-admitted choice, not whether to act.
            // Unread has at most one motion; no-action, missing assets and
            // cooldown-reduced singleton sets need no asynchronous query.
            if (options.Length == 0 || _inferencePurpose == ContextualInferencePurpose.RankOnly &&
                (fallback is null || options.Length < 2)) return Finish(now, fallback);
            _pending = new(++_version, Math.Min(currentEvidence.ValidUntil, now + ContextualInferenceBoundary.MaximumBudgetMs + 1), unread, fallback, options, currentEvidence, recent);
            pending = _pending;
        }
        var result = _inference.Select(now, pending.Version, pending.ValidUntil,
            unread ? ContextualSelectionContext.UnreadIdle : ContextualSelectionContext.NormalIdle,
            pending.Fallback?.Trigger, (_inferencePurpose == ContextualInferencePurpose.RankOnly
                ? options.Select(c => (MotionTriggerId?)c.Trigger)
                : options.Select(c => (MotionTriggerId?)c.Trigger).Append(null)).ToArray(), pending.Evidence.Features, pending.RecentActions);
        if (!result.Resolved) return null;
        var selected = result.Choice is { } trigger ? options.Single(c => c.Trigger == trigger) : (Candidate?)null;
        return Finish(now, selected);
    }

    private Candidate? Finish(long now, Candidate? chosen)
    {
        DiscardOffer();
        _playing = chosen;
        _due = chosen is null ? now + next(MotionIdleCatalog.QuietMinMs, MotionIdleCatalog.QuietMaxExclusiveMs) : null;
        return chosen;
    }

    private Candidate[] EligibleNormal(long now, Func<Candidate, bool> available)
    {
        bool sharedCoolingDown = _lastNonBasicEnd is { } last && now - last < MotionIdleCatalog.SharedCooldownMs;
        return MotionIdleCatalog.ForMode(_localSelectionMode).Where(option => !(
            option.HasCooldown && (sharedCoolingDown || (_lastEndByCandidate.TryGetValue(option, out var ended) &&
                now - ended < MotionIdleCatalog.IndividualCooldownMs))) && available(option)).ToArray();
    }

    private Candidate? DrawNormal(Candidate[] eligible, IReadOnlyList<ContextualRecentAction>? history, long now, bool useBackground)
    {
        var plan = ContextualRelativeWeights.Build(eligible, _localSelectionMode, history ?? []);
        if (useBackground && _assistantHeld is { } held)
        {
            if (_assistantProfile is null || now >= _assistantProfile.ExpiresAtMs)
            {
                var source = held.Snapshot.Expression.Origin == AssistantExpressionOrigin.PersonaEstimate
                    ? AssistantIntervalSource.PersonaExpression : AssistantIntervalSource.ObservedWork;
                _assistantProfile = AssistantIntervalProfile.CreateHeld(held, source, now);
            }
            if (_assistantProfile is { } heldProfile)
            {
                plan = heldProfile.ApplyHeld(held, now, eligible, plan);
                // The eligible draw actually consulted this profile. This
                // does not prove that a visible motion was selected or drawn.
                LastConsumedAssistantBackground=held;
            }
        }
        else if (useBackground && _assistantLease is { } lease && now < lease.ExpiresAtMs)
        {
            if (_assistantProfile is null || now >= _assistantProfile.ExpiresAtMs)
            {
                // Persona estimates are expressive only. If absent, the
                // independently observed work rule is the bounded fallback.
                var source = lease.Snapshot.Expression.Origin == AssistantExpressionOrigin.PersonaEstimate
                    ? AssistantIntervalSource.PersonaExpression : AssistantIntervalSource.ObservedWork;
                _assistantProfile = AssistantIntervalProfile.Create(lease, source, now);
            }
            if (_assistantProfile is { } profile)
                plan = profile.Apply(lease, now, eligible, plan);
        }
        var slot = next(0, plan.TotalSlots);
        for(int i=0;i<eligible.Length;i++)
        {
            if (slot < plan.MotionSlots[i]) return eligible[i];
            slot -= plan.MotionSlots[i];
        }
        return null;
    }
}
