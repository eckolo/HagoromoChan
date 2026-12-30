using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace HagoromoChan.Desktop;

internal sealed partial class DesktopPanels
{
    internal event Action<long, long, double>? HistoryMovementCommitted;
    internal event Action? HistoryMovementReset;

    private sealed record CardMovement(ScrollGestureInput Input, long ProjectionVersion,
        int Before, int Target, string TargetId);
    private sealed record BodyMovement(long ProjectionVersion, TextBoxBase Body, double Extent, double Viewport, HistoryBodyMotionLedger Ledger);
    private CardMovement? _pendingMotionCard;
    private BodyMovement? _pendingMotionBody;
    private long _movementProjectionVersion;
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
        // A new wheel can arrive before the WPF ScrollChanged callback. First
        // observe the actual laid-out viewport, then retain still-pending
        // offsets for the same target instead of overwriting the evidence.
        ConfirmHistoryCardMovement();
        ConfirmHistoryBodyMovement();
        var body = card.Body;
        if (HistoryMovementCommitted is null || !MotionViewportIsReal(CaptureHistoryViewport()) ||
            !ReferenceEquals(card, SoleScrollableHistoryCard()) || !body.IsVisible ||
            !body.IsMeasureValid || !body.IsArrangeValid)
        { _pendingMotionBody = null; return ScrollBody(body, delta); }

        var maximum = body.ExtentHeight - body.ViewportHeight;
        var before = body.VerticalOffset;
        if (!double.IsFinite(maximum) || maximum <= .01 || !double.IsFinite(before) || delta == 0)
            return ScrollBody(body, delta);
        var requested = Math.Clamp(before - delta * (48.0 / 120), 0, maximum);
        if (Math.Abs(requested - before) <= .01) return false;
        if (_pendingMotionBody is not { } pending || pending.ProjectionVersion != _movementProjectionVersion ||
            !ReferenceEquals(pending.Body, body) || Math.Abs(pending.Extent-body.ExtentHeight) > .01 ||
            Math.Abs(pending.Viewport-body.ViewportHeight) > .01)
            pending = _pendingMotionBody = new(_movementProjectionVersion, body,
                body.ExtentHeight, body.ViewportHeight, new());
        pending.Ledger.Request(input.Time, before, requested);
        var moved = ScrollBody(body, delta);
        if (!moved) _pendingMotionBody = null;
        return moved;
    }

    private void ConfirmHistoryBodyMovement(ScrollChangedEventArgs e)
    {
        if (_pendingMotionBody is not { } pending ||
            e.OriginalSource is not ScrollViewer viewer || !pending.Body.IsAncestorOf(viewer))
            return;
        if (Math.Abs(e.ExtentHeightChange) > .01 || Math.Abs(e.ViewportHeightChange) > .01)
        { _pendingMotionBody = null; return; }
        if (Math.Abs(e.VerticalChange) > .01) ConfirmHistoryBodyMovement();
    }

    private void ConfirmHistoryBodyMovement()
    {
        if (_pendingMotionBody is not { } pending) return;
        if (!MotionViewVisible || pending.ProjectionVersion != _movementProjectionVersion ||
            Math.Abs(pending.Body.ExtentHeight - pending.Extent) > .01 ||
            Math.Abs(pending.Body.ViewportHeight - pending.Viewport) > .01)
        { _pendingMotionBody = null; return; }
        // ScrollChanged can be raised during measure/arrange, or coalesce
        // several commands into one notification. Keep pending until current
        // scroll offset and actual offered card agree after layout.
        if (_arranging || !_historyStack.IsArrangeValid || !_historyStack.IsMeasureValid ||
            !pending.Body.IsArrangeValid || !pending.Body.IsMeasureValid) return;
        var viewport = CaptureHistoryViewport();
        if (!MotionViewportIsReal(viewport)) return;
        if (!ReferenceEquals(pending.Body, SoleScrollableHistoryCard(viewport)?.Body))
        { _pendingMotionBody = null; return; }
        var committedAt = Environment.TickCount64;
        if (pending.Ledger.Observe(pending.Body.VerticalOffset, committedAt) is { } actual)
            HistoryMovementCommitted?.Invoke(actual.InputAt, committedAt, actual.Units);
        if (!pending.Ledger.Pending) _pendingMotionBody = null;
    }

    private void BeginHistoryCardMovement(ScrollGestureInput input, int before, int target, string targetId)
    {
        CancelPendingHistoryMovement();
        if (HistoryMovementCommitted is not null)
            _pendingMotionCard = new(input, _movementProjectionVersion, before, target, targetId);
    }

    private void ConfirmHistoryCardMovement()
    {
        if (_pendingMotionCard is not { } pending) return;
        if (pending.ProjectionVersion != _movementProjectionVersion || _anchorId != pending.TargetId ||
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
