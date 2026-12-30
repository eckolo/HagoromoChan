using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace HagoromoChan.Desktop;

internal sealed partial class DesktopPanels
{
    private enum VerticalStep { None, History, CloudOlder, OpenComposer, OpenComposerOnly, OpenHistory, CloseHistory, CloseBoth }
    private enum WheelSurface { History, Composer, Navigation, Mascot }
    private const int WheelUnit = 120;
    private const long StageWheelQuietMs = 160;
    private WheelSurface? _previousWheelSurface;
    private int _previousWheelDirection;
    private long _previousWheelMs = long.MinValue;
    private bool _changedStageInWheelBurst;
    private readonly HistoryWheelJourney _historyWheelJourney = new();
    private long _verticalButtonStageGesture;
    internal Func<bool>? DesktopShortcutBlocked { private get; set; }
    internal Func<ScrollGestureTarget, Window, ScrollGestureInput?>? OwnedWheelStarted { private get; set; }
    internal Action? OwnedWheelCanceled { private get; set; }
    // Use the actual owned route, rather than independently guessing from
    // cursor position after a wheel-triggered layout or surface change.
    internal event Action<bool>? PanelWheelInput;

    internal bool OwnedWheelAllowed => !VerticalShortcutBlocked;

    private bool VerticalShortcutBlocked => _closing || _composing ||
        _composerDragActive || (Conversation.IsVisible && !Conversation.IsEnabled) ||
        _historyStack.IsMouseCaptureWithin || _historyScrollBar.IsMouseCaptureWithin || _composerBody.IsMouseCaptureWithin ||
        (DesktopShortcutBlocked?.Invoke() ?? false);

    private VerticalStep InspectVertical(int direction, bool historyFirst = false)
    {
        if (VerticalShortcutBlocked)
            return VerticalStep.None;
        if (!HistoryOpen)
            return ComposerOpen
                ? direction < 0 ? _history.Length == 0 || !CanRestoreShortcutHistory() ? VerticalStep.None : VerticalStep.OpenHistory
                                : VerticalStep.CloseBoth
                : direction < 0 ? VerticalStep.OpenComposer : VerticalStep.None;

        var external = CloudThread(_openedThread) is not null;
        if (_history.Length == 0)
            return direction < 0 && external ? CanRequestOlderCloudPage ? VerticalStep.CloudOlder : VerticalStep.None
                : direction < 0 ? ComposerOpen ? VerticalStep.None : VerticalStep.OpenComposerOnly
                                 : ComposerOpen ? VerticalStep.CloseBoth : VerticalStep.None;
        var viewport = CaptureHistoryViewport();
        var index = HistoryNavigationOrigin(viewport);
        if (!viewport.HasRows && index == _history.Length && _historyIdle.Stage == HistoryIdleStage.Hidden)
            return direction < 0 && _historyMaximum > 0 ? VerticalStep.History : VerticalStep.None;
        if (_historyMaximum <= 0 || !viewport.HasRows || index < 0 || index >= _history.Length)
            return VerticalStep.None;
        // Read-only external detail must be able to reach its provider
        // cursor without opening the composer first. Ordinary SSP retains
        // the existing input-stage priority.
        if (direction < 0 && !ComposerOpen && !external && !historyFirst)
            return CanRestoreShortcutHistory() ? VerticalStep.OpenComposer : VerticalStep.None;
        if (SoleScrollableHistoryCard(viewport) is { } card)
        {
            var offset = card.Body.VerticalOffset;
            var maximum = card.Body.ExtentHeight - card.Body.ViewportHeight;
            if (direction < 0 ? offset > .01 : double.IsFinite(maximum) && maximum - offset > .01)
                return VerticalStep.History;
        }
        if (index + direction >= 0 && index + direction < _history.Length)
            return VerticalStep.History;
        if (direction < 0 && CanRequestOlderCloudPage) return VerticalStep.CloudOlder;
        if (historyFirst && direction < 0 && !ComposerOpen && !external && CanRestoreShortcutHistory())
            return VerticalStep.OpenComposer;
        // A provider cursor, pending request or unavailable body is not a
        // locally verified terminal position for a history-surface transition.
        if (historyFirst && external && (_history[index].CloudEntry is { BodyComplete: false } || _cloudPageRequests.Any(r => r.ThreadId == _openedThread) ||
            _cloudStates.Any(s => s.ThreadId == _openedThread && (s.Loading || s.CatalogPending))))
            return VerticalStep.None;
        return direction > 0 ? VerticalStep.CloseHistory : VerticalStep.None;
    }

    private bool CanRestoreShortcutHistory()
    {
        // Use the authoritative monitor and the current composer measured size.
        // Arrange still decides final width/clipping and owns all display updates.
        var area = NativeDesktop.WorkArea(_owner);
        var scale = NativeDesktop.Scale(_owner);
        var size = NativeDesktop.Bounds(_owner);
        var height = _composerBubble is { } composer
            ? Math.Max(80, Math.Max(composer.ActualHeight, composer.DesiredSize.Height)) : 80;
        var width = Math.Max(0d, area.Width / scale);
        return width >= BubbleLayout.MinimumBodyWidth + 2 * BubbleLayout.FramePadding
            && (area.Height - Math.Min(size.Height, area.Height)) / scale >= height + NavHeight + Gap + 44
            || width >= BubbleLayout.MinimumBodyWidth + 2 * BubbleLayout.FramePadding
            && area.Height / scale >= height + NavHeight + Gap + 44
            && width - size.Width / scale >= BubbleLayout.MinimumBodyWidth + 2 * BubbleLayout.FramePadding;
    }

    private bool ApplyVerticalStage(VerticalStep step)
    {
        var target = step switch
        {
            VerticalStep.OpenComposer => _visibility with { Input = true },
            VerticalStep.OpenComposerOnly or VerticalStep.CloseHistory => new ConversationVisibility(Input: true, History: false),
            VerticalStep.OpenHistory => _visibility with { History = true },
            VerticalStep.CloseBoth => default(ConversationVisibility),
            _ => _visibility
        };
        if (_visibility == target)
            return false;
        if (step == VerticalStep.OpenHistory)
            SetLatestAnchor();
        SetConversation(target, activate: false);
        _wheelRemainder = 0;
        return true;
    }

    private void WireVerticalArrow(RepeatButton button, int direction)
    {
        long gesture = 0;
        long changedGesture = -1;
        button.PreviewMouseLeftButtonDown += (_, _) => gesture = ++_verticalButtonStageGesture;
        button.PreviewKeyDown += (_, e) =>
        {
            if (!e.IsRepeat && e.Key == Key.Space)
                gesture = ++_verticalButtonStageGesture;
        };
        button.Click += (_, _) =>
        {
            var step = InspectVertical(direction);
            if (changedGesture == gesture) return;
            if (step == VerticalStep.History)
            {
                PanelWheelInput?.Invoke(true);
                NavigateHistory(direction, recordInput: true, motionInput: new(Environment.TickCount64, null, HistoryInputKind.Arrow));
                return;
            }
            PanelWheelInput?.Invoke(false);
            if (step == VerticalStep.CloudOlder)
            {
                RequestCloudHistory(_openedThread, older: true, userInitiated: true);
                return;
            }
            if (step == VerticalStep.None)
                return;
            RecordConversationInput(restart: true);
            if (ApplyVerticalStage(step))
                changedGesture = gesture;
        };
    }

    internal void HandleMascotShortcutWheel(MouseWheelEventArgs e)
    {
        if (e.Handled) return;
        ScrollGestureInput? input = null;
        if (!e.Handled && e.Delta != 0 && !VerticalShortcutBlocked)
            input = OwnedWheelStarted?.Invoke(ScrollGestureTarget.Mascot, _owner);
        if (HandleVerticalWheel(WheelSurface.Mascot, e.Delta, input))
            e.Handled = true;
    }

    private void HandleConversationShortcutWheel(MouseWheelEventArgs e)
    {
        var allowed = !e.Handled && e.Delta != 0 && !VerticalShortcutBlocked;
        var draftAttachments = allowed && _draftAttachmentList.IsVisible && IsWheelOver(_draftAttachmentList, e);
        var overDraft = allowed && ComposerOpen && IsWheelOver(MessageInput, e);
        var surface = !allowed ? (WheelSurface?)null :
            IsWheelOver(_navFrame, e) ? WheelSurface.Navigation :
            _composerBubble is { IsVisible: true } composer && IsWheelOver(composer, e) ? WheelSurface.Composer :
            _historyStack.IsVisible && (IsWheelOver(_historyStack, e) || IsWheelOver(_historyScrollBar, e)) ? WheelSurface.History : null;
        // Even consumed/blocked wheels retain the ordinary panel-input gate.
        // Classify the semantic command in HandleVerticalWheel; surface only
        // determines navigation behavior, not the animation evidence.
        if (!allowed || draftAttachments || surface is null) PanelWheelInput?.Invoke(false);
        if (!allowed) return;
        if (draftAttachments)
        {
            OwnedWheelStarted?.Invoke(ScrollGestureTarget.DraftAttachments, Conversation);
            ResetWheelJourney();
            RecordConversationInput();
            return; // The native attachment scroller owns the initial event.
        }
        ScrollGestureInput? input = overDraft ? OwnedWheelStarted?.Invoke(ScrollGestureTarget.DraftEditor, Conversation) : null;
        if (overDraft && ScrollBody(MessageInput, e.Delta))
        {
            PanelWheelInput?.Invoke(false);
            ResetWheelJourney();
            RecordConversationInput();
            e.Handled = true;
            return;
        }
        if (overDraft && !HistoryOpen)
        { PanelWheelInput?.Invoke(false); return; }
        if (surface is { } actual)
        {
            if (!overDraft)
                input = OwnedWheelStarted?.Invoke(actual switch
                {
                    WheelSurface.Navigation => ScrollGestureTarget.Navigation,
                    WheelSurface.Composer => ScrollGestureTarget.Composer,
                    _ => ScrollGestureTarget.History
                }, Conversation);
            if (HandleVerticalWheel(actual, e.Delta, input)) e.Handled = true;
        }
    }

    // The hook has already claimed only a continuation of a real local wheel.
    // Retain its logical route even if the originating HWND now shrank or hid.
    // Do not raise system input or consult the current hover position.
    internal void ContinueOwnedWheel(ScrollGestureTarget target, int delta) =>
        ContinueOwnedWheelAt(target, delta, new(Environment.TickCount64, null));

    internal void ContinueOwnedWheelAt(ScrollGestureTarget target, int delta, ScrollGestureInput input)
    {
        var allowed = delta != 0 && !VerticalShortcutBlocked;
        if (!allowed) { PanelWheelInput?.Invoke(false); return; }
        if (target == ScrollGestureTarget.DraftAttachments)
        {
            PanelWheelInput?.Invoke(false);
            if (!ComposerOpen || !_draftAttachmentList.IsVisible) return;
            ResetWheelJourney();
            RecordConversationInput();
            _draftAttachmentList.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                { RoutedEvent = Mouse.MouseWheelEvent });
            return;
        }
        if (target == ScrollGestureTarget.DraftEditor)
        {
            if (!ComposerOpen) { PanelWheelInput?.Invoke(false); return; }
            if (ScrollBody(MessageInput, delta))
            {
                PanelWheelInput?.Invoke(false);
                ResetWheelJourney();
                RecordConversationInput();
                return;
            }
            if (!HistoryOpen) { PanelWheelInput?.Invoke(false); return; }
        }
        var surface = target switch
        {
            ScrollGestureTarget.Mascot => WheelSurface.Mascot,
            ScrollGestureTarget.Navigation => WheelSurface.Navigation,
            ScrollGestureTarget.Composer or ScrollGestureTarget.DraftEditor => WheelSurface.Composer,
            _ => WheelSurface.History
        };
        HandleVerticalWheel(surface, delta, input);
    }

    internal void ResetWheelJourney() => ResetWheelJourneyCore(preserveHistoryEvidence: false);

    private void ResetWheelJourneyCore(bool preserveHistoryEvidence)
    {
        _wheelRemainder = 0;
        _changedStageInWheelBurst = false;
        _previousWheelSurface = null;
        _historyWheelJourney.Reset();
        if (!preserveHistoryEvidence) ResetHistoryMovementEvidence();
    }

    private bool HandleVerticalWheel(WheelSurface surface, int delta, ScrollGestureInput? physical = null)
    {
        if (delta == 0 || VerticalShortcutBlocked)
        { PanelWheelInput?.Invoke(false); return false; }
        var direction = delta > 0 ? -1 : 1;
        var input = physical ?? new ScrollGestureInput(Environment.TickCount64, null);
        var now = input.Time;
        var sameGesture = _historyWheelJourney.Observe(input);
        var historySurface = surface == WheelSurface.History;
        var sameDirection = direction == _previousWheelDirection;
        var sameSurface = surface == _previousWheelSurface;
        var sameBurst = sameDirection && _previousWheelSurface is not null && sameGesture && now >= _previousWheelMs && now - _previousWheelMs < StageWheelQuietMs;
        if (!sameDirection || !sameSurface || !sameGesture)
        {
            ConfirmHistoryCardMovement();
            ConfirmHistoryBodyMovement();
            CancelPendingHistoryMovement();
        }
        if (!sameDirection || !sameSurface || !(historySurface ? sameGesture : sameBurst))
            _wheelRemainder = 0;
        if (!sameBurst)
            _changedStageInWheelBurst = false;
        _previousWheelDirection = direction;
        _previousWheelMs = now;
        _previousWheelSurface = surface;
        // An owned continuation can arrive at Input priority before the
        // previous body/card command's deferred layout. Reconcile that one
        // pending presentation before choosing another real history move;
        // never infer a viewport from an unarranged candidate or a wheel delta.
        if (MotionViewVisible && !_arranging &&
            (_pendingMotionBody is not null || _pendingMotionCard is not null))
        {
            Conversation.UpdateLayout();
            ConfirmHistoryCardMovement();
            ConfirmHistoryBodyMovement();
        }
        var initial = InspectVertical(direction, historySurface);
        // A composer/navigation/mascot wheel can browse the same real history.
        // No actual movement is inferred from merely entering this route.
        var historyCommand = initial == VerticalStep.History;
        var historyEndpoint = historySurface && HistoryOpen && initial == VerticalStep.None;
        PanelWheelInput?.Invoke(historyCommand || historyEndpoint);
        MotionTrace?.Invoke("wheel", $"{surface} step={initial} delta={delta} generation={(input.Generation.HasValue ? 1 : 0)}");
        if (!historyCommand && !historyEndpoint) ResetHistoryMovementEvidence();
        input = input with { Kind = surface switch {
            WheelSurface.History => HistoryInputKind.WheelHistory,
            WheelSurface.Mascot => HistoryInputKind.WheelMascot,
            WheelSurface.Composer => HistoryInputKind.WheelComposer,
            _ => HistoryInputKind.WheelNavigation } };
        if (historySurface && HistoryOpen && (_historyMaximum <= 0 ||
            !CaptureHistoryViewport().HasRows || initial == VerticalStep.None))
        {
            _historyWheelJourney.ConsumeHistory();
            _wheelRemainder = 0;
            return true;
        }
        if (initial == VerticalStep.None) return false;
        if (!historySurface && _changedStageInWheelBurst) return true;
        if (initial != VerticalStep.History && initial != VerticalStep.CloudOlder && !_historyWheelJourney.AllowsStage(historySurface))
        {
            _wheelRemainder = 0;
            return true;
        }
        RecordConversationInput();
        if (initial == VerticalStep.History && SoleScrollableHistoryCard() is { } entry &&
            ScrollObservedHistoryBody(entry, delta, input))
        {
            _historyWheelJourney.ConsumeBody();
            _wheelRemainder = 0;
            return true;
        }
        // A sole body is its own real continuous viewport. Once this lease
        // moved within it, both endpoints stop there; adjacent card/provider
        // moves are discrete selection and require a new edge-directed lease.
        if (!_historyWheelJourney.AllowsCardTransition(historySurface))
        {
            _wheelRemainder = 0;
            return true;
        }
        var total = (long)_wheelRemainder + delta;
        // WPF wheel messages normally carry one or a small number of notches.
        // Bound processing of malformed input rather than loop on an arbitrary delta.
        _wheelRemainder = (int)Math.Clamp(total, -WheelUnit * 16L, WheelUnit * 16L);
        var movedHistory = false;
        while (Math.Abs(_wheelRemainder) >= WheelUnit)
        {
            _wheelRemainder -= Math.Sign(_wheelRemainder) * WheelUnit;
            var step = InspectVertical(direction, historySurface);
            if (step == VerticalStep.None)
                break;
            if (step == VerticalStep.CloudOlder)
            {
                _historyWheelJourney.ConsumeHistory();
                RequestCloudHistory(_openedThread, older: true, userInitiated: true);
                _wheelRemainder = 0;
                break;
            }
            if (step != VerticalStep.History)
            {
                if (!movedHistory && _historyWheelJourney.AllowsStage(historySurface) && ApplyVerticalStage(step))
                {
                    _changedStageInWheelBurst = true;
                    _historyWheelJourney.ChangeStage();
                }
                _wheelRemainder = 0;
                break;
            }
            // A multi-notch card navigation can reveal an oversized body.
            // Recheck the actual viewport before another discrete step.
            if (SoleScrollableHistoryCard() is { } nextBody &&
                ScrollObservedHistoryBody(nextBody, -direction * WheelUnit, input))
            {
                _historyWheelJourney.ConsumeBody();
                _wheelRemainder = 0;
                break;
            }
            NavigateHistory(direction, recordInput: false, motionInput: input);
            _historyWheelJourney.ConsumeHistory();
            movedHistory = true;
            if (Math.Abs(_wheelRemainder) >= WheelUnit)
                Conversation.UpdateLayout();
        }
        return true;
    }
}
