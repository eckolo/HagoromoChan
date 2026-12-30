namespace HagoromoChan.Desktop;

// Evidence is local and ephemeral. It contains no message text, thread ID,
// window name, or external-provider work classification.
internal enum ContextualReactionKind { Confusion, ReaderResearch }
[Flags]
internal enum ContextualFeature { None = 0, RapidVisibleHistory = 1, MultipleConfirmedReplies = 2, ConfirmedReaderResearch = 4 }

internal sealed class ContextualReactionSelection
{
    internal const long MovementWindowMs = 1200, QuietMs = 420, EpisodeGapMs = 650,
        MovementStartFreshnessMs = 210, MovementExpiryMs = 1500,
        BriefMovementWindowMs = 700, RapidResponseCooldownMs = 4000,
        AwaitingDwellMs = 2000, AwaitingExpiryMs = 5000,
        SharedCooldownMs = 10000, IndividualCooldownMs = 30000;
    internal const double MovementThreshold = 3, BriefMovementThreshold = 2, BodyUnitDip = 48;
    internal readonly record struct Offer(ContextualReactionKind Kind, long Version, long EligibleAt, long ValidUntil, ContextualFeature Features = ContextualFeature.None);
    private readonly Queue<(long InputAt, long CommitAt, double Units)> _moves = new();
    private long? _lastMove, _lastCommit, _rapidSince;
    private bool _movementConsumed, _awaitingConsumed;
    private long? _awaitingSince, _awaitingRequestedAt, _lastAwaitingObservation, _awaitingInvalidatedAt;
    private long _version;
    private string? _readerOperation;
    private long _readerSince, _readerUntil;
    internal const long ReaderDwellMs = 1000;
    private long? _lastEnd;
    private ContextualReactionKind? _playing;
    private readonly Dictionary<ContextualReactionKind, long> _lastEndByKind = [];

    // Positive signed units mean a newer card or larger actual body offset.
    // Reject invalid/late confirmation, not merely a raw wheel or requested offset.
    public void ObserveMovement(long inputAt, long committedAt, double signedUnits)
    {
        if (inputAt < 0 || committedAt < inputAt || committedAt - inputAt >= MovementExpiryMs ||
            !double.IsFinite(signedUnits) || Math.Abs(signedUnits) <= .01 ||
            _lastMove is long prior && inputAt < prior ||
            _lastCommit is long previousCommit && committedAt < previousCommit)
            return;

        // A reversal is another actual display change, not a reset of
        // the user's browsing episode. A prolonged gap does end the episode.
        if (_lastMove is not long last || inputAt - last >= EpisodeGapMs ||
            _lastCommit is long oldCommit && committedAt-oldCommit >= EpisodeGapMs)
            ResetMovement();
        else if (inputAt - last >= MovementStartFreshnessMs)
            _rapidSince = null; // fresh presentation, never borrow a dormant offer boundary
        _lastMove = inputAt;
        _lastCommit = committedAt;
        // Bound retained evidence to the current rolling interval. Capping a
        // single input to 16 units follows the existing malformed-wheel guard;
        // even 16 units are only counted after actual movement is confirmed.
        while (_moves.TryPeek(out var first) && committedAt - first.CommitAt >= MovementWindowMs)
            _moves.Dequeue();
        if (_moves.Count >= 128) _moves.Dequeue();
        _moves.Enqueue((inputAt, committedAt, Math.Min(Math.Abs(signedUnits), 16)));
        // The reaction's onset is causal: the qualifying visual changes are known
        // only after presentation commits, not at the first wheel command.
        if (ThresholdAt(committedAt) is not null)
            _rapidSince ??= committedAt;
        else
            _rapidSince = null;
        ++_version;
    }

    public void ResetMovement()
    {
        _moves.Clear();
        _lastMove = _lastCommit = _rapidSince = null;
        _movementConsumed = false;
        ++_version;
    }

    public void ObserveAwaiting(int? confirmedCount, long requestedAt, long receivedAt)
    {
        if (requestedAt < 0 || receivedAt < requestedAt ||
            _lastAwaitingObservation is long latest && requestedAt < latest ||
            _awaitingInvalidatedAt is long invalidated && requestedAt <= invalidated)
            return;
        _lastAwaitingObservation = requestedAt;
        if (confirmedCount is null or < 2 || receivedAt - requestedAt >= AwaitingExpiryMs)
        {
            ResetAwaiting();
            return;
        }
        // An observed gap of five seconds means there was no continuous
        // confirmed count, even if the next response happens to be >= 2.
        if (_awaitingRequestedAt is not long previous || receivedAt - previous >= AwaitingExpiryMs)
        {
            ResetAwaiting();
            _awaitingSince = receivedAt;
        }
        _awaitingRequestedAt = requestedAt;
        ++_version;
    }

    // A newly confirmed reply makes the previous authoritative count
    // insufficient, even if it was still within the freshness TTL. A later
    // request must observe the count again; never infer a decremented value.
    public void InvalidateAwaitingAfterReply(long now)
    {
        if (now < 0 || _awaitingInvalidatedAt is long previous && now < previous) return;
        _awaitingInvalidatedAt = now;
        ResetAwaiting();
    }

    // Only Desktop-validated absolute monotonic leases; no queue or work-kind guess.
    public void ObserveReaderActivity(string? operation, long validUntil, long now)
    {
        if (operation is null || now < 0 || validUntil <= now || validUntil - now > 15000)
        {
            if (_readerOperation is null) return;
            _readerOperation = null;
            ++_version;
            return;
        }
        if (!string.Equals(_readerOperation, operation, StringComparison.Ordinal) || now >= _readerUntil)
        {
            _readerSince = now;
            _readerOperation = operation;
            ++_version;
        }
        if (_readerUntil != validUntil) ++_version;
        _readerUntil = validUntil;
    }

    public bool IsReaderCurrent(long now) => _readerOperation is not null && now < _readerUntil &&
        now >= _readerSince + ReaderDwellMs;

    public Offer? ProposeReader(long now, bool safeContext, bool sharedReady, bool available)
    {
        var kind = ContextualReactionKind.ReaderResearch;
        if (!safeContext || !sharedReady || !available || _playing.HasValue || !IsReaderCurrent(now) ||
            _lastEnd is long end && now - end < SharedCooldownMs ||
            _lastEndByKind.TryGetValue(kind, out var prior) && now - prior < IndividualCooldownMs)
            return null;
        return new(kind, _version, _readerSince + ReaderDwellMs, _readerUntil, ContextualFeature.ConfirmedReaderResearch);
    }

    public bool TryStartReader(Offer offer, long now)
    {
        if (offer.Kind != ContextualReactionKind.ReaderResearch || _playing.HasValue ||
            offer.Version != _version || now < offer.EligibleAt || now >= offer.ValidUntil ||
            !IsReaderCurrent(now) || _lastEnd is long end && now - end < SharedCooldownMs ||
            _lastEndByKind.TryGetValue(offer.Kind, out var prior) && now - prior < IndividualCooldownMs)
            return false;
        _playing = offer.Kind;
        ++_version;
        return true;
    }

    private void ResetAwaiting()
    {
        _awaitingRequestedAt = _awaitingSince = null;
        _awaitingConsumed = false;
        ++_version;
    }

    public void Reset()
    {
        ResetMovement();
        ResetAwaiting();
        _lastAwaitingObservation = null;
        _awaitingInvalidatedAt = null;
        _playing = null;
        _readerOperation = null;
    }

    // A rapid episode is visible travel, not a queued gesture. Keep the
    // neutral gaze preference through continued rapid movement even after
    // its finite acting response was consumed. The lease quiet interval
    // models the end of operation; no unrelated input extends it.
    // Measure crowded, confirmed visual changes, not wheel speed or
    // net displacement. Three separate real inputs changing the presentation
    // within 700 ms are enough to be crowded, or four within 1.2 s.
    // Accumulated fractional body travel must still be meaningful; one
    // large jump or a packet carrying many notches is a single operation.
    private long? ThresholdAt(long now)
    {
        double total = 0, brief = 0;
        long? sustainedUntil = null, briefUntil = null;
        int distinct = 0, briefDistinct = 0;
        long? lastInput = null;
        foreach (var move in _moves.Reverse())
        {
            if (now - move.CommitAt >= MovementWindowMs) break;
            total += move.Units;
            bool newInput = lastInput != move.InputAt;
            if (newInput) { distinct++; lastInput = move.InputAt; }
            if (distinct >= 4 && total >= MovementThreshold) sustainedUntil ??= move.CommitAt + MovementWindowMs;
            if (now - move.CommitAt >= BriefMovementWindowMs) continue;
            brief += move.Units;
            if (newInput) briefDistinct++;
            if (briefDistinct >= 3 && brief >= BriefMovementThreshold) briefUntil ??= move.CommitAt + BriefMovementWindowMs;
        }
        return sustainedUntil is null ? briefUntil : briefUntil is null ? sustainedUntil :
            Math.Max(sustainedUntil.Value, briefUntil.Value);
    }

    internal bool VisibleNavigationActive(long now) =>
        _lastCommit is long committed &&
        now >= committed && now < committed + QuietMs &&
        _moves.Count > 0;
    internal bool RapidMovementActive(long now) =>
        _rapidSince is long since && now >= since && VisibleNavigationActive(now) && ThresholdAt(now) is not null;

    private (long EligibleAt, long Until)? Movement(long now)
    {
        if (_movementConsumed || !RapidMovementActive(now) ||
            _lastMove is not long last || _rapidSince is not long since ||
            now >= last + MovementStartFreshnessMs || ThresholdAt(now) is not long threshold)
            return null;
        return (since, Math.Min(last + MovementStartFreshnessMs, threshold));
    }

    private bool RapidReady(long now) => !_lastEndByKind.TryGetValue(ContextualReactionKind.Confusion, out var end) ||
        now - end >= RapidResponseCooldownMs;
    private bool OrdinaryReady(long now, ContextualReactionKind kind) =>
        (_lastEnd is not long end || now - end >= SharedCooldownMs) &&
        (!_lastEndByKind.TryGetValue(kind, out var prior) || now - prior >= IndividualCooldownMs);

    internal string Diagnose(long now) =>
        $"units={_moves.Where(m=>now-m.CommitAt<MovementWindowMs).Sum(m=>m.Units):F3} observations={_moves.Count} distinctInputs={_moves.Select(m=>m.InputAt).Distinct().Count()} " +
        $"lastAge={(_lastMove is long at ? now-at : -1)} rapid={RapidMovementActive(now)} " +
        $"fresh={Movement(now) is not null} consumed={_movementConsumed} rapidCooldown={(_lastEndByKind.TryGetValue(ContextualReactionKind.Confusion,out var end) ? Math.Max(0,RapidResponseCooldownMs-(now-end)) : 0)} " +
        $"sharedCooldown={(_lastEnd is long shared ? Math.Max(0,SharedCooldownMs-(now-shared)) : 0)} playing={_playing}";

    private (long EligibleAt, long Until)? Awaiting(long now)
    {
        if (_awaitingConsumed || _awaitingSince is not long since || _awaitingRequestedAt is not long at ||
            now < since + AwaitingDwellMs || now >= at + AwaitingExpiryMs)
            return null;
        return (since + AwaitingDwellMs, at + AwaitingExpiryMs);
    }

    // All caller gates, availability and cooldowns must be satisfied. This is
    // a read-only offer; neither missing art nor a missed boundary consumes it.
    public Offer? Propose(long now, bool safeContext, bool sharedReady, Func<ContextualReactionKind,bool> available,
        ContextualFeature allowedFeatures = ContextualFeature.RapidVisibleHistory | ContextualFeature.MultipleConfirmedReplies)
    {
        var kind = ContextualReactionKind.Confusion;
        if (_playing.HasValue || !safeContext) return null;
        // A current user action is not an ordinary idle lottery. It has
        // its own finite-response refractory interval and episode latch.
        var movement = allowedFeatures.HasFlag(ContextualFeature.RapidVisibleHistory) && RapidReady(now) ? Movement(now) : null;
        var waiting = allowedFeatures.HasFlag(ContextualFeature.MultipleConfirmedReplies) && sharedReady &&
            OrdinaryReady(now, kind) ? Awaiting(now) : null;
        if (movement is null && waiting is null || !available(kind)) return null;
        var eligibleAt = Math.Min(movement?.EligibleAt ?? long.MaxValue, waiting?.EligibleAt ?? long.MaxValue);
        // An offer carrying two causes cannot retain a rapid scroll tag
        // after that cause expires. The next observation may independently
        // propose still-valid waiting evidence.
        var until = Math.Min(movement?.Until ?? long.MaxValue, waiting?.Until ?? long.MaxValue);
        return new(kind, _version, eligibleAt, until,
            (movement is not null ? ContextualFeature.RapidVisibleHistory : ContextualFeature.None) |
            (waiting is not null ? ContextualFeature.MultipleConfirmedReplies : ContextualFeature.None));
    }

    // Preparation is read-only. The same version, evidence and absolute
    // deadline must survive until the first frame is actually accepted.
    private (bool Movement, bool Waiting) Startable(Offer offer, long now)
    {
        if (_playing.HasValue || offer.Version != _version || offer.Kind != ContextualReactionKind.Confusion ||
            now < offer.EligibleAt || now >= offer.ValidUntil)
            return default;
        var movement = offer.Features.HasFlag(ContextualFeature.RapidVisibleHistory) && RapidReady(now) && Movement(now) is not null;
        var waiting = offer.Features.HasFlag(ContextualFeature.MultipleConfirmedReplies) &&
            OrdinaryReady(now, offer.Kind) && Awaiting(now) is not null;
        return (movement, waiting);
    }

    public bool CanStart(Offer offer, long now)
    {
        var causes = Startable(offer, now);
        return causes.Movement || causes.Waiting;
    }

    // No cooldown or source episode is consumed by a prepared image that
    // missed the deadline. Only the presentation commit calls this.
    public bool TryStart(Offer offer, long now)
    {
        var (movement, waiting) = Startable(offer, now);
        if (!movement && !waiting) return false;
        _movementConsumed |= movement;
        _awaitingConsumed |= waiting;
        _playing = offer.Kind;
        ++_version;
        return true;
    }

    public void End(ContextualReactionKind kind, long endedAt)
    {
        if (_playing != kind) return;
        _playing = null;
        _lastEnd = endedAt;
        _lastEndByKind[kind] = endedAt;
        ++_version;
    }
}

// Pure validation used by the actual WPF observation path. A requested
// navigation, synthetic layout, or unconfirmed offset cannot create evidence.
internal static class HistoryMotionConfirmation
{
    public static double CardUnits(int before, int requested, int actual, bool actuallyPresented) =>
        actuallyPresented && before >= 0 && actual >= 0 && requested == actual &&
        Math.Abs((long)requested - before) == 1 ? actual - before : 0;
}

// Tracks local body-scroll commands until the real, laid-out viewport reports
// one of their requested offsets. Multiple WPF commands and notifications may
// coalesce: never sum raw wheel requests or require the final event's change
// to be relative to the last command. Count only actual navigation since the
// last confirmed visible offset, exactly once. Geometry/surface/identity are
// additionally guarded by DesktopPanels before each observation.
internal sealed class HistoryBodyMotionLedger
{
    internal readonly record struct Confirmation(long InputAt, double Units);
    private const int MaxRequests = 32;
    private const double Epsilon = .01;
    private readonly List<(long At, double Offset)> _requests = [];
    private double _before;
    private int _direction;
    internal bool Pending => _requests.Count > 0;

    internal void Clear() => _requests.Clear();

    internal void Request(long at, double before, double requested)
    {
        if (at < 0 || !double.IsFinite(before) || !double.IsFinite(requested) ||
            Math.Abs(requested-before) <= Epsilon)
            return;
        var direction = Math.Sign(requested-before);
        if (Pending && (at < _requests[^1].At || at - _requests[0].At >= ContextualReactionSelection.MovementExpiryMs ||
            at - _requests[^1].At >= ScrollGestureLease.QuietMs || direction != _direction ||
            Math.Abs(before - _before) > Epsilon && !_requests.Any(r => Math.Abs(r.Offset-before) <= Epsilon)))
            Clear();
        if (!Pending) { _before = before; _direction = direction; }
        // Multiple notches may submit the same offset before layout. Its one
        // actual traversal remains one observation. A later matching request
        // gives the physical end of this burst, not additional movement.
        _requests.Add((at, requested));
        if (_requests.Count > MaxRequests) Clear(); // bounded, fail closed
    }

    internal Confirmation? Observe(double actual, long now)
    {
        if (!Pending) return null;
        if (!double.IsFinite(actual) || now < _requests[0].At ||
            now - _requests[0].At >= ContextualReactionSelection.MovementExpiryMs)
        { Clear(); return null; }
        if (Math.Abs(actual-_before) <= Epsilon) return null; // not moved yet
        int matched = _requests.FindLastIndex(r => Math.Abs(r.Offset-actual) <= Epsilon);
        if (matched < 0 || Math.Sign(actual-_before) != _direction || now < _requests[matched].At)
        { Clear(); return null; } // unrelated offset or impossible time
        var observed = new Confirmation(_requests[matched].At,
            (actual-_before)/ContextualReactionSelection.BodyUnitDip);
        _before = actual;
        _requests.RemoveRange(0, matched+1);
        // An earlier target that is no longer traversed must not be counted
        // again if WPF coalesces or drops queued requests.
        _requests.RemoveAll(r => Math.Sign(r.Offset-actual) != _direction || Math.Abs(r.Offset-actual) <= Epsilon);
        return observed;
    }
}

// The inference contract contains only bounded meaning-level features and local
// candidate identities. No message, thread, operation or window identifiers,
// UI components, raw evidence, artwork or action execution are exposed.
internal readonly record struct ContextualInferenceSnapshot(long RequestId, long Version,
    long Deadline, IReadOnlyList<ContextualReactionSelection.Offer> Candidates);
internal readonly record struct ContextualInferenceDecision(long RequestId, long Version,
    ContextualReactionKind? Choice);
internal interface IContextualInference
{
    ValueTask<ContextualInferenceDecision> InferAsync(ContextualInferenceSnapshot snapshot, CancellationToken cancellationToken);
}

// The local default is synchronous, deterministic, and follows the already
// gated priority order. Alternative inference is isolated from the UI thread;
// at most one unresolved call is retained and no work queue is created.
internal sealed class ContextualInferenceBoundary(IContextualInference? alternative = null, int budgetMs = ContextualInferenceBoundary.DefaultBudgetMs)
{
    internal const int DefaultBudgetMs = 100, MaximumBudgetMs = 2000;
    private readonly int _budgetMs = budgetMs is >= 1 and <= MaximumBudgetMs ? budgetMs :
        throw new ArgumentOutOfRangeException(nameof(budgetMs));
    private Task<ContextualInferenceDecision>? _flight;
    private CancellationTokenSource? _cancellation;
    private Task? _cancelling;
    private ContextualInferenceSnapshot? _snapshot;
    private long _requestId;
    private bool _resolved;
    private ContextualReactionKind? _choice;
    internal bool HasCompletedInference => _flight?.IsCompleted == true;

    public ContextualReactionSelection.Offer? Select(long now, params ContextualReactionSelection.Offer[] candidates)
    {
        if (candidates.Length == 0 || candidates.Any(c => now < c.EligibleAt || now >= c.ValidUntil || c.Version != candidates[0].Version) ||
            candidates.Select(c => c.Kind).Distinct().Count() != candidates.Length)
        { Discard(); return null; }
        var fallback = candidates[0];
        if (alternative is null) return fallback;
        if (_snapshot is not { } old || !old.Candidates.SequenceEqual(candidates))
        {
            Discard();
            // Old unfinished work may hang forever. Never queue a second call,
            // never use its result for different evidence, and fall back now.
            if (_flight is not null) return fallback;
            ObserveCompleted();
            var deadline = now + Math.Min((long)_budgetMs, candidates.Min(c => c.ValidUntil) - now);
            if (deadline <= now) return fallback;
            var snapshot = new ContextualInferenceSnapshot(++_requestId, fallback.Version, deadline,
                Array.AsReadOnly(candidates.ToArray()));
            _snapshot = snapshot;
            _cancellation = new();
            var token = _cancellation.Token;
            _flight = Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                return await alternative.InferAsync(snapshot, token).ConfigureAwait(false);
            });
            return null;
        }
        if (!_resolved)
        {
            // Expiry wins even if a late answer arrived just before this tick.
            if (now >= old.Deadline)
            { _choice = fallback.Kind; _resolved = true; CancelPending(); ObserveCompleted(); }
            else if (_flight is { IsCompleted: true } completed)
            {
                _choice = fallback.Kind;
                if (completed.IsCompletedSuccessfully)
                {
                    var decision = completed.Result;
                    if (decision.RequestId == old.RequestId && decision.Version == old.Version &&
                        (decision.Choice is null || candidates.Any(c => c.Kind == decision.Choice)))
                        _choice = decision.Choice;
                }
                _resolved = true;
                ObserveCompleted();
            }
            else return null;
        }
        return _choice is { } kind ? candidates.Single(c => c.Kind == kind) : null;
    }

    public void Discard()
    {
        _snapshot = null;
        _resolved = false;
        CancelPending();
        ObserveCompleted();
    }

    // Cancellation callbacks supplied by an adapter must never execute on the
    // UI thread. Retain the one-flight fence even if cancellation is ignored.
    private void CancelPending()
    {
        if (_flight is { IsCompleted: false } && _cancellation is not null && _cancelling is null)
            _cancelling = _cancellation.CancelAsync();
    }

    private void ObserveCompleted()
    {
        if (_flight is not { IsCompleted: true } completed || _cancelling is { IsCompleted: false }) return;
        _ = completed.Exception; // observe fault without leaking provider text
        _ = _cancelling?.Exception;
        _cancellation?.Dispose();
        _flight = null;
        _cancellation = null;
        _cancelling = null;
    }
}
