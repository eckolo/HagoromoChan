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
internal enum HistoryInputKind { Unspecified, WheelHistory, WheelMascot, WheelComposer, WheelNavigation, Arrow, ScrollBar, ViewChange }
internal readonly record struct ScrollGestureInput(long Time, long? Generation, HistoryInputKind Kind = HistoryInputKind.Unspecified);

internal sealed class HistoryWheelJourney
{
    private ScrollGestureInput? _previous;
    internal bool HistoryConsumed { get; private set; }
    internal bool BodyConsumed { get; private set; }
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
    internal void ConsumeBody() => BodyConsumed = HistoryConsumed = true;
    internal bool AllowsCardTransition(bool historySurface) => !historySurface || !BodyConsumed;
    internal void ChangeStage() => StageChanged = true;
    internal bool AllowsStage(bool historySurface) => !historySurface || (!HistoryConsumed && !StageChanged);
    internal void Reset()
    {
        _previous = null;
        HistoryConsumed = BodyConsumed = StageChanged = false;
    }
}

// Display the one real continuous scroll surface. Other retained or candidate
// history rows are discrete navigation targets, not part of this viewport.
internal readonly record struct HistoryScrollPosition(double Value, double Maximum, double Viewport, bool Visible)
{
    internal static HistoryScrollPosition From(bool actuallyPresented, double extent, double viewport, double offset)
    {
        if (!actuallyPresented || !double.IsFinite(extent) || !double.IsFinite(viewport) ||
            !double.IsFinite(offset) || viewport <= 0 || extent - viewport <= .01)
            return default;
        var maximum = extent - viewport;
        return new(Math.Clamp(offset, 0, maximum), maximum, viewport, true);
    }
}
