using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace HagoromoChan.Desktop;

internal sealed partial class DesktopPanels
{
    internal event Action<long, long, double>? HistoryMovementCommitted;
    internal event Action? HistoryMovementReset;
    internal Action<string, string>? MotionTrace { get; set; }
    private static bool Within(DependencyObject? source, FrameworkElement control) =>
        source is not null && IsThreadShortcutWithin(source, control);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DependencyObject,object> HistoryMotionControls = new();
    private static void MarkHistoryMotionControl(DependencyObject control) => HistoryMotionControls.GetValue(control,_=>new object());
    private static bool MarkedHistoryMotionControl(DependencyObject? source)
    {
        for (var item=source; item is not null; item=ThreadShortcutParent(item))
            if (HistoryMotionControls.TryGetValue(item,out _) || item is ThreadSummaryButton) return true;
        return false;
    }
    internal bool IsHistoryNavigationControl(DependencyObject? source) =>
        MarkedHistoryMotionControl(source) || Within(source, _older) || Within(source, _newer) || Within(source, _historyScrollBar) ||
        Within(source, _historyMode) || Within(source, _bookmarkMode) || Within(source, _composerTitle) ||
        _threadCards.Values.Any(c=>Within(source,c.Element)) ||
        _liveHistory.Values.Any(c=>Within(source,c.HeaderAction) || Within(source,c.Back) ||
            Within(source,c.Disclosure) || Within(source,c.Format));
    internal bool IsHistoryPointerCandidate(DependencyObject? source)
    {
        if (IsHistoryNavigationControl(source)) return true;
        if (!Within(source,_historyStack)) return false;
        for (var item=source; item is not null && item!=_historyStack; item=ThreadShortcutParent(item))
            if (item is ButtonBase or System.Windows.Documents.Hyperlink or System.Windows.Controls.MenuItem)
                return false;
        return true;
    }
    internal bool HistoryNavigationCaptured => IsHistoryNavigationControl(System.Windows.Input.Mouse.Captured as DependencyObject);
    internal bool IsHistoryBrowserKey(System.Windows.Input.KeyEventArgs e) =>
        !_closing && !_composing && HistoryOpen && ThreadShortcutDirection(e) != 0;

    // Only an explicit user view command may produce a discrete presentation
    // observation. Use real offered row identities internally to compare before
    // and after; never log them. Projection/layout changes from receive,
    // resize, read receipts and provider updates cannot create such a command.
    private sealed record PresentationStamp(string? Thread, bool Chronological, bool Bookmarks, string Rows)
    {
        public string Mode => Bookmarks ? "bookmarks" : Thread is not null ? "detail" : Chronological ? "chronological" : "threads";
    }
    private PresentationStamp? CapturePresentation()
    {
        var viewport = CaptureHistoryViewport();
        if (!MotionViewportIsReal(viewport)) return null;
        var rows = _history.Skip(viewport.First).Take(viewport.Count)
            .Select(r => r.Id + ":" + (_liveHistory.TryGetValue(r.Id,out var c) ? $"{c.Collapsed}:{ReferenceEquals(c.Body,c.Plain)}:{c.AttachmentStrip?.Visibility}" : "summary"));
        return new(_openedThread,_chronological,BookmarkViewOpen,string.Join("\n",rows));
    }
    private int _presentationChangeDepth;
    private long _presentationChangeVersion;
    private sealed class PresentationObservation(DesktopPanels owner, PresentationStamp? before, long inputAt) : IDisposable
    {
        public void Dispose() => owner.EndUserPresentationChange(before,inputAt);
    }
    private IDisposable BeginUserPresentationChange(long? physicalAt = null)
    {
        var outer = _presentationChangeDepth++ == 0;
        if (outer) ++_presentationChangeVersion;
        var before = outer ? CapturePresentation() : null;
        if (outer) MotionTrace?.Invoke("request",$"ViewChange prior={before?.Mode ?? "unoffered"}");
        if (before is not null)
        {
            ConfirmHistoryCardMovement();
            ConfirmHistoryBodyMovement();
            CancelPendingHistoryMovement();
            PanelWheelInput?.Invoke(true);
        }
        return new PresentationObservation(this,before,physicalAt ?? Environment.TickCount64);
    }
    private void EndUserPresentationChange(PresentationStamp? before,long inputAt)
    {
        if (--_presentationChangeDepth != 0 || before is null) return;
        // Arrange publishes the selected presentation. A delayed render or
        // unrelated reprojection must not be mistaken for this operation.
        var version = _presentationChangeVersion;
        var projection = _movementProjectionVersion;
        var expectedThread = _openedThread;
        var expectedMode = (_chronological,BookmarkViewOpen);
        var expectedIntent = _conversationIntent;
        void Confirm()
        {
            if (version != _presentationChangeVersion || projection != _movementProjectionVersion || expectedThread != _openedThread ||
                expectedMode != (_chronological,BookmarkViewOpen) || expectedIntent != _conversationIntent ||
                Environment.TickCount64 - inputAt >= ContextualReactionSelection.MovementExpiryMs)
            { MotionTrace?.Invoke("reject","ViewChange stale-or-superseded"); return; }
            var after = CapturePresentation();
            if (after is null || after == before)
            { MotionTrace?.Invoke("reject","ViewChange unchanged-or-not-offered"); return; }
            var now = Environment.TickCount64;
            MotionTrace?.Invoke("commit",$"ViewChange units=1 from={before.Mode} to={after.Mode} delay={now-inputAt}");
            HistoryMovementCommitted?.Invoke(inputAt,now,1);
        }
        if (!_arrangeQueued && !_arranging && _historyStack.IsArrangeValid && _historyStack.IsMeasureValid) Confirm();
        else Conversation.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,new Action(Confirm));
    }

    private sealed record CardMovement(ScrollGestureInput Input, long ProjectionVersion,
        int Before, int Target, string TargetId);
    private sealed record BodyMovement(long ProjectionVersion, TextBoxBase Body, double Extent, double Viewport, HistoryInputKind Kind, HistoryBodyMotionLedger Ledger);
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

    private void ResetHistoryMovementEvidence(string reason="history-boundary")
    {
        CancelPendingHistoryMovement();
        if (_presentationChangeDepth==0) ++_presentationChangeVersion;
        MotionTrace?.Invoke("reset", reason);
        HistoryMovementReset?.Invoke();
    }

    private bool ScrollObservedHistoryBody(HistoryCard card, int delta, ScrollGestureInput input)
    {
        var body = card.Body;
        var maximum = body.ExtentHeight - body.ViewportHeight;
        var before = body.VerticalOffset;
        if (!double.IsFinite(maximum) || maximum <= .01 || !double.IsFinite(before) || delta == 0)
            return ScrollBody(body, delta);
        var requested = Math.Clamp(before - delta * (48.0 / 120), 0, maximum);
        return SeekObservedHistoryBody(card, requested, input);
    }

    private bool SeekObservedHistoryBody(HistoryCard card, double requested, ScrollGestureInput input)
    {
        // Correlate only real requested offsets on the currently offered body.
        ConfirmHistoryCardMovement();
        ConfirmHistoryBodyMovement();
        var body = card.Body;
        var before = body.VerticalOffset;
        if (Math.Abs(requested - before) <= .01) return false;
        if (HistoryMovementCommitted is not null && MotionViewportIsReal(CaptureHistoryViewport()) &&
            ReferenceEquals(card, SoleScrollableHistoryCard()) && body.IsVisible &&
            body.IsMeasureValid && body.IsArrangeValid)
        {
            if (_pendingMotionBody is not { } pending || pending.ProjectionVersion != _movementProjectionVersion ||
                !ReferenceEquals(pending.Body, body) || pending.Kind != input.Kind ||
                Math.Abs(pending.Extent-body.ExtentHeight) > .01 ||
                Math.Abs(pending.Viewport-body.ViewportHeight) > .01)
                pending = _pendingMotionBody = new(_movementProjectionVersion, body,
                    body.ExtentHeight, body.ViewportHeight, input.Kind, new());
            pending.Ledger.Request(input.Time, before, requested);
            MotionTrace?.Invoke("request", $"{input.Kind} body units={(requested-before)/48:F3}");
        }
        else
        {
            _pendingMotionBody = null;
            MotionTrace?.Invoke("reject", $"{input.Kind} unreal-body");
        }
        body.ScrollToVerticalOffset(requested);
        return true;
    }

    private void ConfirmHistoryBodyMovement(ScrollChangedEventArgs e)
    {
        if (_pendingMotionBody is not { } pending ||
            e.OriginalSource is not ScrollViewer viewer || !pending.Body.IsAncestorOf(viewer))
            return;
        if (Math.Abs(e.ExtentHeightChange) > .01 || Math.Abs(e.ViewportHeightChange) > .01)
        { _pendingMotionBody = null; MotionTrace?.Invoke("reject","body-geometry-changed"); return; }
        if (Math.Abs(e.VerticalChange) > .01) ConfirmHistoryBodyMovement();
    }

    private void ConfirmHistoryBodyMovement()
    {
        if (_pendingMotionBody is not { } pending) return;
        if (!MotionViewVisible || pending.ProjectionVersion != _movementProjectionVersion ||
            Math.Abs(pending.Body.ExtentHeight - pending.Extent) > .01 ||
            Math.Abs(pending.Body.ViewportHeight - pending.Viewport) > .01)
        { _pendingMotionBody = null; MotionTrace?.Invoke("reject","body-hidden-or-projection-changed"); return; }
        // ScrollChanged can be raised during measure/arrange, or coalesce
        // several commands into one notification. Keep pending until current
        // scroll offset and actual offered card agree after layout.
        if (_arranging || !_historyStack.IsArrangeValid || !_historyStack.IsMeasureValid ||
            !pending.Body.IsArrangeValid || !pending.Body.IsMeasureValid) return;
        var viewport = CaptureHistoryViewport();
        if (!MotionViewportIsReal(viewport)) return;
        if (!ReferenceEquals(pending.Body, SoleScrollableHistoryCard(viewport)?.Body))
        { _pendingMotionBody = null; MotionTrace?.Invoke("reject","body-no-longer-offered"); return; }
        var committedAt = Environment.TickCount64;
        if (pending.Ledger.Observe(pending.Body.VerticalOffset, committedAt) is { } actual)
        {
            MotionTrace?.Invoke("commit", $"{pending.Kind} body units={actual.Units:F3} delay={committedAt-actual.InputAt}");
            HistoryMovementCommitted?.Invoke(actual.InputAt, committedAt, actual.Units);
        }
        if (!pending.Ledger.Pending) _pendingMotionBody = null;
    }

    private void BeginHistoryCardMovement(ScrollGestureInput input, int before, int target, string targetId)
    {
        CancelPendingHistoryMovement();
        if (HistoryMovementCommitted is not null)
        {
            _pendingMotionCard = new(input, _movementProjectionVersion, before, target, targetId);
            MotionTrace?.Invoke("request", $"{input.Kind} card units={target-before}");
        }
    }

    private void ConfirmHistoryCardMovement()
    {
        if (_pendingMotionCard is not { } pending) return;
        if (pending.ProjectionVersion != _movementProjectionVersion || _anchorId != pending.TargetId ||
            Environment.TickCount64 - pending.Input.Time >= ContextualReactionSelection.MovementExpiryMs ||
            !MotionViewVisible)
        {
            _pendingMotionCard = null;
            MotionTrace?.Invoke("reject","card-stale-hidden-or-projection-changed");
            return;
        }
        if (_arranging || !_historyStack.IsArrangeValid || !_historyStack.IsMeasureValid) return;
        var viewport = CaptureHistoryViewport();
        if (!MotionViewportIsReal(viewport) || viewport.First != pending.Target) return;
        _pendingMotionCard = null;
        var units = HistoryMotionConfirmation.CardUnits(pending.Before, pending.Target, viewport.First, true);
        if (units != 0)
        {
            MotionTrace?.Invoke("commit", $"{pending.Input.Kind} card units={units:F3} delay={Environment.TickCount64-pending.Input.Time}");
            HistoryMovementCommitted?.Invoke(pending.Input.Time, Environment.TickCount64, units);
        }
    }
}
