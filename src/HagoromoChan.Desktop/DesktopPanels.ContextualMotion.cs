using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace HagoromoChan.Desktop;

internal sealed partial class DesktopPanels
{
    internal event Action<long, long, double>? HistoryMovementCommitted;
    internal event Action? HistoryMovementReset;

    private sealed record CardMovement(ScrollGestureInput Input, HistoryRow[] Projection,
        int Before, int Target, string TargetId);
    private sealed record BodyMovement(ScrollGestureInput Input, HistoryRow[] Projection,
        TextBoxBase Body, double Before, double Requested, double Extent, double Viewport);
    private CardMovement? _pendingMotionCard;
    private BodyMovement? _pendingMotionBody;
    private string? _movementProjectionThread;
    private (bool Chronological, bool Bookmarks) _movementProjectionMode;

    private bool MotionViewVisible => !_closing && HistoryOpen && Conversation.IsVisible &&
        _historyStack.IsVisible && !_historyReadMaskedByRetreat;

    private bool MotionViewportIsReal(HistoryViewport viewport)
    {
        if (!MotionViewVisible || !viewport.HasRows) return false;
        var id = _history[viewport.First].Id;
        FrameworkElement? first = _liveHistory.TryGetValue(id, out var card) ? card.Card :
            _threadCards.TryGetValue(id, out var summary) ? summary.Element : null;
        return first is not null && IsLaidOutHistoryCard(first);
    }

    private void CancelPendingHistoryMovement()
    {
        _pendingMotionCard = null;
        _pendingMotionBody = null;
    }

    private void ResetHistoryMovementEvidence()
    {
        CancelPendingHistoryMovement();
        HistoryMovementReset?.Invoke();
    }

    private bool ScrollObservedHistoryBody(HistoryCard card, int delta, ScrollGestureInput input)
    {
        // Resolve previous discrete movement before accepting a new input.
        ConfirmHistoryCardMovement();
        var body = card.Body;
        if (HistoryMovementCommitted is null || !MotionViewportIsReal(CaptureHistoryViewport()) ||
            !ReferenceEquals(card, SoleScrollableHistoryCard()) || !body.IsVisible ||
            !body.IsMeasureValid || !body.IsArrangeValid)
            return ScrollBody(body, delta);

        var maximum = body.ExtentHeight - body.ViewportHeight;
        var before = body.VerticalOffset;
        if (!double.IsFinite(maximum) || maximum <= .01 || !double.IsFinite(before) || delta == 0)
            return ScrollBody(body, delta);
        var requested = Math.Clamp(before - delta * (48.0 / 120), 0, maximum);
        if (Math.Abs(requested - before) <= .01) return false;
        // A later, uncommitted input supersedes the requested offset. One
        // actual ScrollChanged event can contribute at most once.
        _pendingMotionBody = new(input, _history, body, before, requested, body.ExtentHeight, body.ViewportHeight);
        var moved = ScrollBody(body, delta);
        if (!moved) _pendingMotionBody = null;
        return moved;
    }

    private void ConfirmHistoryBodyMovement(ScrollChangedEventArgs e)
    {
        if (_pendingMotionBody is not { } pending ||
            e.OriginalSource is not ScrollViewer viewer || !pending.Body.IsAncestorOf(viewer))
            return;
        if (Math.Abs(e.VerticalChange) <= .01 && Math.Abs(e.ExtentHeightChange) <= .01 &&
            Math.Abs(e.ViewportHeightChange) <= .01) return;
        _pendingMotionBody = null;
        if (!MotionViewportIsReal(CaptureHistoryViewport()) || !ReferenceEquals(pending.Projection, _history) ||
            !ReferenceEquals(pending.Body, SoleScrollableHistoryCard()?.Body) ||
            Math.Abs(pending.Body.ExtentHeight - pending.Extent) > .01 ||
            Math.Abs(pending.Body.ViewportHeight - pending.Viewport) > .01)
            return;
        var units = HistoryMotionConfirmation.BodyUnits(pending.Before, pending.Requested,
            e.VerticalOffset, e.VerticalChange, e.ExtentHeightChange, e.ViewportHeightChange);
        var committedAt = Environment.TickCount64;
        if (units != 0 && Math.Abs(pending.Body.VerticalOffset - e.VerticalOffset) <= .01 &&
            committedAt >= pending.Input.Time && committedAt - pending.Input.Time < ContextualReactionSelection.MovementExpiryMs)
            HistoryMovementCommitted?.Invoke(pending.Input.Time, committedAt, units);
    }

    private void BeginHistoryCardMovement(ScrollGestureInput input, int before, int target, string targetId)
    {
        CancelPendingHistoryMovement();
        if (HistoryMovementCommitted is not null)
            _pendingMotionCard = new(input, _history, before, target, targetId);
    }

    private void ConfirmHistoryCardMovement()
    {
        if (_pendingMotionCard is not { } pending) return;
        if (!ReferenceEquals(pending.Projection, _history) || _anchorId != pending.TargetId ||
            Environment.TickCount64 - pending.Input.Time >= ContextualReactionSelection.MovementExpiryMs ||
            !MotionViewVisible)
        {
            _pendingMotionCard = null;
            return;
        }
        if (_arranging || !_historyStack.IsArrangeValid || !_historyStack.IsMeasureValid) return;
        var viewport = CaptureHistoryViewport();
        if (!MotionViewportIsReal(viewport) || viewport.First != pending.Target) return;
        _pendingMotionCard = null;
        var units = HistoryMotionConfirmation.CardUnits(pending.Before, pending.Target, viewport.First, true);
        if (units != 0)
            HistoryMovementCommitted?.Invoke(pending.Input.Time, Environment.TickCount64, units);
    }
}
