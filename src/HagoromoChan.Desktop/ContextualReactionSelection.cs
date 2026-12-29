namespace HagoromoChan.Desktop;

// Evidence is local and ephemeral. It contains no message text, thread ID,
// window name, or external-provider work classification.
internal enum ContextualReactionKind { Confusion, ReaderResearch }

internal sealed class ContextualReactionSelection
{
    internal const long MovementWindowMs = 1000, QuietMs = 350, MovementExpiryMs = 1500,
        AwaitingDwellMs = 2000, AwaitingExpiryMs = 5000,
        SharedCooldownMs = 10000, IndividualCooldownMs = 30000;
    internal const double MovementThreshold = 6, BodyUnitDip = 48;
    internal readonly record struct Offer(ContextualReactionKind Kind, long Version, long EligibleAt, long ValidUntil);
    private readonly Queue<(long At, double Units)> _moves = new();
    private long? _lastMove;
    private int _direction;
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
            _lastMove is long prior && inputAt < prior)
            return;

        var direction = Math.Sign(signedUnits);
        if (_lastMove is not long last || inputAt - last >= QuietMs || direction != _direction)
            ResetMovement();
        _direction = direction;
        _lastMove = inputAt;
        // Bound retained evidence to the current rolling second. Capping a
        // single input to 16 units follows the existing malformed-wheel guard;
        // even 16 units are only counted after actual movement is confirmed.
        while (_moves.TryPeek(out var first) && inputAt - first.At >= MovementWindowMs)
            _moves.Dequeue();
        if (_moves.Count >= 128) _moves.Dequeue();
        _moves.Enqueue((inputAt, Math.Min(Math.Abs(signedUnits), 16)));
        ++_version;
    }

    public void ResetMovement()
    {
        _moves.Clear();
        _lastMove = null;
        _direction = 0;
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
        return new(kind, _version, _readerSince + ReaderDwellMs, _readerUntil);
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

    private (long EligibleAt, long Until)? Movement(long now)
    {
        if (_movementConsumed || _lastMove is not long last || now < last + QuietMs ||
            now >= last + MovementExpiryMs || _moves.Sum(move => move.Units) < MovementThreshold)
            return null;
        return (last + QuietMs, last + MovementExpiryMs);
    }

    private (long EligibleAt, long Until)? Awaiting(long now)
    {
        if (_awaitingConsumed || _awaitingSince is not long since || _awaitingRequestedAt is not long at ||
            now < since + AwaitingDwellMs || now >= at + AwaitingExpiryMs)
            return null;
        return (since + AwaitingDwellMs, at + AwaitingExpiryMs);
    }

    // All caller gates, availability and cooldowns must be satisfied. This is
    // a read-only offer; neither missing art nor a missed boundary consumes it.
    public Offer? Propose(long now, bool safeContext, bool sharedReady, Func<ContextualReactionKind,bool> available)
    {
        var kind = ContextualReactionKind.Confusion;
        if (_playing.HasValue || !safeContext || !sharedReady || _lastEnd is long end && now - end < SharedCooldownMs ||
            _lastEndByKind.TryGetValue(kind, out var prior) && now - prior < IndividualCooldownMs)
            return null;
        var movement = Movement(now);
        var waiting = Awaiting(now);
        if (movement is null && waiting is null || !available(kind)) return null;
        var eligibleAt = Math.Min(movement?.EligibleAt ?? long.MaxValue, waiting?.EligibleAt ?? long.MaxValue);
        var until = Math.Max(movement?.Until ?? long.MinValue, waiting?.Until ?? long.MinValue);
        return new(kind, _version, eligibleAt, until);
    }

    // Recheck version and time, as two conditions may converge into one
    // candidate. Start consumes only currently eligible source episodes.
    public bool TryStart(Offer offer, long now)
    {
        if (_playing.HasValue || offer.Version != _version || offer.Kind != ContextualReactionKind.Confusion ||
            now < offer.EligibleAt || now >= offer.ValidUntil ||
            _lastEnd is long end && now - end < SharedCooldownMs ||
            _lastEndByKind.TryGetValue(offer.Kind, out var prior) && now - prior < IndividualCooldownMs)
            return false;
        var movement = Movement(now) is not null;
        var waiting = Awaiting(now) is not null;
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
    public static double BodyUnits(double before, double requested, double actual,
        double actualChange, double extentChange, double viewportChange)
    {
        if (!double.IsFinite(before) || !double.IsFinite(requested) || !double.IsFinite(actual) ||
            !double.IsFinite(actualChange) || !double.IsFinite(extentChange) || !double.IsFinite(viewportChange) ||
            Math.Abs(extentChange) > .01 || Math.Abs(viewportChange) > .01 ||
            Math.Abs(actual - requested) > .01 || Math.Abs(actual - before - actualChange) > .01)
            return 0;
        return Math.Abs(actual - before) <= .01 ? 0 :
            (actual - before) / ContextualReactionSelection.BodyUnitDip;
    }

    public static double CardUnits(int before, int requested, int actual, bool actuallyPresented) =>
        actuallyPresented && before >= 0 && actual >= 0 && requested == actual &&
        Math.Abs((long)requested - before) == 1 ? actual - before : 0;
}
