namespace HagoromoChan.Desktop;

internal enum ScrollGestureTarget { History, Composer, Navigation, Mascot, DraftEditor, DraftAttachments }

// Pure, short-lived ownership of an already received SSP wheel gesture.
// Deliberate cancellation invalidates a dispatched-but-not-yet-applied delta.
internal sealed class ScrollGestureLease
{
    internal const long QuietMs = 250;
    private long _last;
    private long _generation;
    private ScrollGestureTarget? _target;

    internal bool Active => _target.HasValue;
    internal long Begin(ScrollGestureTarget target, long now)
    {
        _target = target;
        _last = now;
        return ++_generation;
    }

    internal bool TryContinue(long now, bool allowed, out ScrollGestureTarget target, out long generation)
    {
        target = default;
        generation = 0;
        if (!allowed || Expire(now) || _target is not { } captured)
        {
            Cancel();
            return false;
        }
        _last = now;
        target = captured;
        generation = _generation;
        return true;
    }

    internal bool Expire(long now)
    {
        if (!Active || now >= _last && now - _last < QuietMs) return false;
        Cancel();
        return true;
    }

    internal bool IsCurrent(long generation) => Active && generation == _generation;

    internal void Cancel()
    {
        if (!Active) return;
        _target = null;
        ++_generation;
    }
}
