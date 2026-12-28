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

// Physical input timestamps travel through dispatcher delivery. The lease
// generation is authoritative when present; local fallback uses its quiet
// interval, never the time at which an owned callback happens to run.
internal readonly record struct ScrollGestureInput(long Time, long? Generation);

internal sealed class HistoryWheelJourney
{
    private ScrollGestureInput? _previous;
    internal bool HistoryConsumed { get; private set; }
    internal bool StageChanged { get; private set; }
    internal bool Observe(ScrollGestureInput input)
    {
        var same = _previous is { } last && (input.Generation is { } generation && last.Generation is { } previous
            ? generation == previous
            : input.Time >= last.Time && input.Time - last.Time < ScrollGestureLease.QuietMs);
        if (!same) Reset();
        _previous = input;
        return same;
    }
    internal void ConsumeHistory() => HistoryConsumed = true;
    internal void ChangeStage() => StageChanged = true;
    internal bool AllowsStage(bool historySurface) => !historySurface || (!HistoryConsumed && !StageChanged);
    internal void Reset()
    {
        _previous = null;
        HistoryConsumed = StageChanged = false;
    }
}

// One logical position in the loaded projection, not a claim about provider
// total height. Each row owns one unit; an exposed sole long body supplies
// the fractional location within its unit.
internal readonly record struct HistoryScrollPosition(double Value, double Viewport, bool Visible)
{
    internal static HistoryScrollPosition From(int count, int first, int last, int active,
        double offset, double maximum, double bodyViewport)
    {
        if (count <= 0 || first < 0 || last < first || last >= count || active < 0 || active >= count)
            return default;
        var body = first == last && first == active && double.IsFinite(maximum) && maximum > .01;
        if (!body && first == 0 && last == count - 1) return default;
        var fraction = body ? Math.Clamp(offset / maximum, 0, 1)
            : first == 0 ? 0 : last == count - 1 ? 1 : .5;
        var position = body ? active + fraction : first == 0 ? 0 : last == count - 1 ? count : active + fraction;
        var visible = body ? Math.Clamp(bodyViewport / (bodyViewport + maximum), .01, 1) : last - first + 1;
        // ScrollBar thumb size is Viewport / (Maximum + Viewport).
        var viewport = visible >= count ? count * 100 : visible * count / (count - visible);
        return new(position, viewport, true);
    }

    internal static (int Row, double Fraction) Target(int count, double value)
    {
        if (count <= 0 || !double.IsFinite(value)) return (-1, 0);
        value = Math.Clamp(value, 0, count);
        var row = Math.Min(count - 1, (int)Math.Floor(value));
        return (row, value - row);
    }
}
