namespace HagoromoChan.Desktop;

// Local semantic observations alone are not an activation or permission to
// play an unavailable action. No thread, message, artwork or window identity
// leaves the capture component.
[Flags]
internal enum ContextualFeature
{
    None = 0, RapidVisibleHistory = 1, MultipleConfirmedReplies = 2
}

internal readonly record struct ContextualEvidence(long Version, ContextualFeature Features, long ValidUntil)
{
    internal static ContextualEvidence Empty => new(0, ContextualFeature.None, long.MaxValue);
}

internal sealed class ContextualObservation
{
    internal const long MovementWindowMs = 1000, QuietMs = 350, MovementExpiryMs = 1500,
        AwaitingDwellMs = 2000, AwaitingExpiryMs = 5000;
    internal const double MovementThreshold = 6, BodyUnitDip = 48;
    private readonly Queue<(long At, double Units)> _moves = new();
    private long? _lastMove, _movementInvalidatedAt;
    private int _direction;
    private long? _awaitingSince, _awaitingRequestedAt, _lastAwaitingObservation, _awaitingInvalidatedAt;
    private long _version;

    public void ObserveMovement(long inputAt, long committedAt, double signedUnits)
    {
        if (inputAt < 0 || committedAt < inputAt || committedAt - inputAt >= MovementExpiryMs ||
            !double.IsFinite(signedUnits) || Math.Abs(signedUnits) <= .01 ||
            _lastMove is long prior && inputAt < prior ||
            _movementInvalidatedAt is long invalidated && inputAt < invalidated)
            return;
        var direction = Math.Sign(signedUnits);
        if (_lastMove is not long last || inputAt - last >= QuietMs || direction != _direction)
            ResetMovement();
        _direction = direction;
        _lastMove = inputAt;
        while (_moves.TryPeek(out var first) && inputAt - first.At >= MovementWindowMs)
            _moves.Dequeue();
        if (_moves.Count >= 128) _moves.Dequeue();
        _moves.Enqueue((inputAt, Math.Min(Math.Abs(signedUnits), 16)));
        ++_version;
    }

    public void ResetMovement()
    {
        if (_lastMove.HasValue || _moves.Count != 0)
            ++_version;
        _moves.Clear();
        _lastMove = null;
        _direction = 0;
    }

    public void ObserveAwaiting(int? confirmedCount, long requestedAt, long receivedAt)
    {
        if (requestedAt < 0 || receivedAt < requestedAt ||
            _lastAwaitingObservation is long latest && (requestedAt < latest || requestedAt == latest && confirmedCount is >= 2) ||
            _awaitingInvalidatedAt is long invalidated && requestedAt <= invalidated)
            return;
        _lastAwaitingObservation = requestedAt;
        if (confirmedCount is null or < 2 || receivedAt - requestedAt >= AwaitingExpiryMs)
        {
            ResetAwaiting();
            return;
        }
        if (_awaitingRequestedAt is not long previous || receivedAt - previous >= AwaitingExpiryMs)
        {
            ResetAwaiting();
            _awaitingSince = receivedAt;
        }
        _awaitingRequestedAt = requestedAt;
        ++_version;
    }

    public void InvalidateAwaitingAfterReply(long now)
    {
        if (now < 0 || _awaitingInvalidatedAt is long previous && now < previous) return;
        _awaitingInvalidatedAt = now;
        ResetAwaiting();
    }

    private void ResetAwaiting()
    {
        if (_awaitingRequestedAt.HasValue || _awaitingSince.HasValue)
            ++_version;
        _awaitingRequestedAt = _awaitingSince = null;
    }

    // A disabled/restarted view cannot resurrect a request sent before the
    // safety boundary. Pending WPF candidates are also reset at their source.
    public void Reset(long now)
    {
        ResetMovement();
        if (now >= 0)
            _movementInvalidatedAt = Math.Max(now, _movementInvalidatedAt ?? 0);
        InvalidateAwaitingAfterReply(now);
    }

    // Quiet window is a feature for an optional selector, not an instruction
    // to suppress the ordinary gaze or to fabricate an unregistered motion.
    public ContextualEvidence Snapshot(long now)
    {
        ContextualFeature features = ContextualFeature.None;
        long expires = long.MaxValue;
        if (_lastMove is long last && now >= last + QuietMs &&
            now < last + MovementExpiryMs && _moves.Sum(move => move.Units) >= MovementThreshold)
        {
            features |= ContextualFeature.RapidVisibleHistory;
            expires = Math.Min(expires,last+MovementExpiryMs);
        }
        if (_awaitingSince is long since && _awaitingRequestedAt is long at &&
            now >= since + AwaitingDwellMs && now < at + AwaitingExpiryMs)
        {
            features |= ContextualFeature.MultipleConfirmedReplies;
            expires = Math.Min(expires,at+AwaitingExpiryMs);
        }
        return new(_version,features,expires);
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
        if (Pending && (at < _requests[^1].At || at - _requests[0].At >= ContextualObservation.MovementExpiryMs ||
            at - _requests[^1].At >= ContextualObservation.QuietMs || direction != _direction ||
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
            now - _requests[0].At >= ContextualObservation.MovementExpiryMs)
        { Clear(); return null; }
        if (Math.Abs(actual-_before) <= Epsilon) return null; // not moved yet
        int matched = _requests.FindLastIndex(r => Math.Abs(r.Offset-actual) <= Epsilon);
        if (matched < 0 || Math.Sign(actual-_before) != _direction || now < _requests[matched].At)
        { Clear(); return null; } // unrelated offset or impossible time
        var observed = new Confirmation(_requests[matched].At,
            (actual-_before)/ContextualObservation.BodyUnitDip);
        _before = actual;
        _requests.RemoveRange(0, matched+1);
        // An earlier target that is no longer traversed must not be counted
        // again if WPF coalesces or drops queued requests.
        _requests.RemoveAll(r => Math.Sign(r.Offset-actual) != _direction || Math.Abs(r.Offset-actual) <= Epsilon);
        return observed;
    }
}

