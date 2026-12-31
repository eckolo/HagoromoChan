using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace HagoromoChan.Desktop;

public partial class MainWindow
{
    private readonly ReactionInbox _reactionInbox = new();
    private readonly CharacterReactionState _reactions;
    private readonly WindowActivityGaze _windowGaze = new();
    private readonly CursorGaze _cursorGaze = new();
    private readonly CharacterReactionArtwork _reactionArtwork;
    private readonly DispatcherTimer _reactionTimer = new(DispatcherPriority.Background);
    private readonly ReactionFrameWake _reactionFrameWake = new();
    private ReactionDiagnostic? _reactionDiagnostic;
    private DispatcherTimer? _historyPriorityTimer;
    private bool _historyArtworkPreparationQueued;
    private long _lastHistoryPanelActivity = long.MinValue / 2;
    private long? _contextSourceAssignedAt;
    private ContextualFeature _contextRenderingCause;
    private string? _reactionRequestId;
    private bool _animationUnavailable;
    private bool _gazeSampling;
    private bool _reactionsClosed;
    private bool _mascotFirstFrame;
    private bool _startupArtworkPrepared;

    private void ObserveInitialMascotFrame()
    {
        if (!_initialized || !_mascotFirstFrame) return;
        if (!_startupArtworkPrepared)
        {
            _startupArtworkPrepared = true;
            if (AnimationsEnabled)
            {
                _reactionArtwork.PrepareStandardLocalMotion(LocalMotionCells.Startup);
                _reactionArtwork.PrepareStandardLocalMotion(LocalMotionCells.DirectionalLook);
                _reactionArtwork.PrepareStandardLocalMotion(LocalMotionCells.Failed);
            }
        }
        // Date the gesture after the standard atlas has been decoded, never
        // spend the first authored exposure on cold preparation.
        _reactions.ObserveStartup(_initialized, _mascotFirstFrame, Environment.TickCount64);
        RenderReactions(this, EventArgs.Empty);
        if (!_historyArtworkPreparationQueued)
        {
            _historyArtworkPreparationQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(() =>
            {
                if (_reactionsClosed || !AnimationsEnabled || _pointerDown || _reactionArtwork.UsesCustomPack ||
                    Environment.TickCount64 - _lastHistoryPanelActivity < 350) return;
                _reactionArtwork.PrepareStandardLocalMotion(LocalMotionCells.Confusion);
            }));
        }
    }

    private void StartReactions()
    {
        RestingSilhouette.Source = MascotImage.Source;
        _reactionTimer.Tick += RenderReactions;
        SystemParameters.StaticPropertyChanged += ReactionSystemSettingChanged;
        ApplyReactionSettings();
    }

    private void ReactionSystemSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
            Dispatcher.InvokeAsync(ApplyReactionSettings);
    }

    private bool AnimationsEnabled => !_animationUnavailable && _reactionArtwork.CanAnimate
        && _preferences.ShouldAnimate(SystemParameters.ClientAreaAnimation);

    private void ApplyReactionSettings()
    {
        if (_reactionsClosed || !_initialized) return;
        _reactions.SetEnabled(AnimationsEnabled, Environment.TickCount64);
        if (_localExitQueued)
        {
            if (_reactions.ShutdownReady)
                FinishLocalExit();
            return;
        }
        RefreshReactionSuspension();
    }

    private void RefreshReactionSuspension()
    {
        if (!_initialized || _reactionsClosed || _localExitQueued) return;
        var suspended = _pointerDown;
        _reactions.Suspend(suspended, Environment.TickCount64, dragging: _dragging);
        if (!AnimationsEnabled || suspended)
        {
            _reactionTimer.Stop();
            ResetWindowGaze();
            _cursorGaze.Reset();
            // With a custom pack its resting frame also owns the baseline size/pose.
            if (AnimationsEnabled)
                RenderReactions(this, EventArgs.Empty);
            else
            {
                MascotImage.Source = RestingSilhouette.Source;
            }
            return;
        }
        RenderReactions(this, EventArgs.Empty);
        if (!_animationUnavailable)
            _reactionTimer.Start();
    }

    private void ResetWindowGaze()
    {
        if (!_gazeSampling) return;
        _windowGaze.Reset();
        _gazeSampling = false;
    }

    private void ObservePanelCursorActivity(bool historyWheel = false)
    {
        if (_reactionTimer.IsEnabled)
        {
            var now = Environment.TickCount64;
            _lastHistoryPanelActivity = now;
            _cursorGaze.NotePanelInteraction(now);
            _reactions.ObservePanelInput(now, historyWheel);
            _reactionDiagnostic?.Write("panel-input", $"history={historyWheel}");
        }
    }

    private void ObserveConfirmedHistoryMovement(long inputAt, long committedAt, double signedUnits)
    {
        _reactions.ObserveHistoryMovement(inputAt, committedAt, signedUnits);
        SchedulePriorityHistoryFrame();
    }

    private bool NeedHistoryFrame(long now) => _reactionTimer.IsEnabled && !_reactionsClosed &&
        _reactions.NeedsPriorityHistoryFrame(now);

    private void SchedulePriorityHistoryFrame()
    {
        var now = Environment.TickCount64;
        if (!NeedHistoryFrame(now)) return;
        if (!_reactionFrameWake.TryQueue(now, true))
        {
            // A threshold can arrive just after a normal sample. Do not
            // depend on the Background timer receiving a turn before expiry.
            if (_historyPriorityTimer is null)
            {
                _historyPriorityTimer = new DispatcherTimer(DispatcherPriority.Input)
                { Interval = TimeSpan.FromMilliseconds(ReactionFrameWake.MinimumIntervalMs) };
                _historyPriorityTimer.Tick += (_, _) =>
                {
                    _historyPriorityTimer.Stop();
                    var at = Environment.TickCount64;
                    if (_reactionFrameWake.TryQueue(at, NeedHistoryFrame(at))) QueueHistoryFrame();
                };
            }
            if (!_historyPriorityTimer.IsEnabled) _historyPriorityTimer.Start();
            return;
        }
        QueueHistoryFrame();
    }

    private void QueueHistoryFrame()
    {
        // Same renderer, never synchronously inside wheel/layout callbacks.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            var at = Environment.TickCount64;
            if (_reactionFrameWake.TryTake(at, NeedHistoryFrame(at))) RenderReactions(this, EventArgs.Empty);
        }));
    }

    private void NotifyLocalAcceptance()
    {
        if (!_pendingAccepted || _reactionRequestId is null
            || !string.Equals(_pending?.RequestId, _reactionRequestId, StringComparison.OrdinalIgnoreCase))
            return;
        _reactions.SendAccepted(_reactionRequestId, Environment.TickCount64);
        _reactionRequestId = null;
    }

    private void PlaySendFailure()
    {
        // Prepare the local drawing before its playback clock, even if the
        // failure arrives before first-render preparation or after DPI change.
        if (AnimationsEnabled) _reactionArtwork.PrepareStandardLocalMotion(LocalMotionCells.Failed);
        _reactions.Fail(Environment.TickCount64);
    }

    private void RenderReactions(object? sender, EventArgs e)
    {
        if (_reactionsClosed) return;
        try
        {
            var now = Environment.TickCount64;
            _reactionFrameWake.NoteSample(now);
            (double X, double Y)? target = null;
            (double X, double Y)? cursorDirection = null;
            var waiting = _reactions.WaitingForReply;
            if (!_localExitQueued && AnimationsEnabled && !_pointerDown && _contextMenu is not { IsOpen: true }
                && _lastBounds is { } mascot)
            {
                var cursor = NativeDesktop.TryCursor();
                if (cursor is { } at)
                    cursorDirection = _cursorGaze.Sample(mascot, _lastScale, at.X, at.Y, now);
                if (_historyLoaded && (waiting || !_connectionProblem))
                {
                    _gazeSampling = true;
                    target = _windowGaze.Sample(mascot);
                }
                else ResetWindowGaze();
            }
            else ResetWindowGaze();

            // Observations are demand, never an override of the selected frame.
            _reactions.ObserveCursor(cursorDirection ?? (waiting ? null : target), cursorDirection.HasValue);
            var evidence = GetVerifiedReaderActivity(now);
            var readerIdentity = evidence is null ? null :
                $"{evidence.SessionId:D}:{evidence.OperationId}:{evidence.ThreadId}";
            _reactions.ObserveReaderActivity(readerIdentity, evidence?.ExpiresAt ?? 0, now);
            if (waiting)
                _reactions.ObserveWindow(target?.X ?? 0, target?.Y ?? 0, now);

            var leftPressed = System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed;
            var historyHeld = leftPressed && System.Windows.Input.Mouse.Captured is DependencyObject capture &&
                (Window.GetWindow(capture) == _panels.Conversation || Window.GetWindow(capture) == _panels.Status) &&
                !_panels.HistoryNavigationCaptured;
            // Read again after cursor/window queries and reader observation;
            // these are not part of the physical start-freshness budget.
            now = Environment.TickCount64;
            _reactions.ObservePanelInputHeld(_imeComposing || _compositionJustEnded || historyHeld, now);
            var frame = _reactions.Sample(now, deferConfusionPresentation: true);
            if (_localExitQueued && _reactions.ShutdownReady)
            {
                FinishLocalExit();
                return;
            }

            ImageSource ImageFor(ReactionFrame pose)
            {
                var direction = (X: pose.GazeX, Y: pose.GazeY);
                if (pose.LooksAtUnread && _lastBounds is { } bounds) direction = _panels.UnreadDirection(bounds);
                return _reactionArtwork.Frame(pose.Artwork, pose.ArtworkProgress, direction.X, direction.Y, pose.ArtworkCell);
            }

            var image = ImageFor(frame);
            // If image creation or earlier selection crossed the physical
            // freshness boundary, do not publish the stale first frame.
            // No episode/cooldown has yet been consumed. Choose a safe
            // background without retrying the same action this render.
            if (frame.RequiresPresentationCommit &&
                !_reactions.CommitPreparedConfusion(Environment.TickCount64))
            {
                now = Environment.TickCount64;
                frame = _reactions.Sample(now, allowConfusionStart: false);
                image = ImageFor(frame);
            }
            var changed = !ReferenceEquals(image, MascotImage.Source);
            if (changed) MascotImage.Source = image;
            var presented = Environment.TickCount64;
            _reactionFrameWake.NoteSample(presented);
            if (frame.RequiresPresentationCommit && _reactionDiagnostic is not null)
            {
                // A one-shot compositor opportunity is not proof of physical
                // display, but separates source assignment from WPF rendering.
                CompositionTarget.Rendering -= ObserveFirstContextRendering;
                _contextSourceAssignedAt=presented;
                _contextRenderingCause=_reactions.PlayingContextFeatures;
                CompositionTarget.Rendering += ObserveFirstContextRendering;
            }
            _reactionDiagnostic?.Write("render", $"pose={frame.Pose} artwork={frame.Artwork} cell={frame.ArtworkCell} changed={changed} elapsed={frame.ElapsedMs} cause={_reactions.PlayingContextFeatures} sampleAge={presented-now} cursor={cursorDirection.HasValue} waitWindow={target.HasValue} held={historyHeld} enabled={AnimationsEnabled}");
            // Continue servicing visible early cells at bounded Input
            // priority during the actual crowded operation, even between
            // its events. Once quiet, normal playback resumes unchanged.
            if (frame.Pose == ReactionPose.Confusion &&
                _reactions.PlayingContextFeatures.HasFlag(ContextualFeature.RapidVisibleHistory))
                SchedulePriorityHistoryFrame();
            // The same playback result supplies its cadence; short drawn frames
            // need a tick within the shortest exposure without changing other poses.
            var interval = frame.SamplingIntervalMs;
            if (_reactionTimer.Interval.TotalMilliseconds != interval)
                _reactionTimer.Interval = TimeSpan.FromMilliseconds(interval);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
            or COMException or NotSupportedException or System.IO.IOException)
        {
            Trace.TraceWarning("Character animation disabled: {0}", error.GetType().Name);
            _animationUnavailable = true;
            _reactionTimer.Stop();
            _reactions.SetEnabled(false, Environment.TickCount64);
            ResetWindowGaze();
            _cursorGaze.Reset();
            MascotImage.Source = RestingSilhouette.Source;
            if (_localExitQueued)
                FinishLocalExit();
        }
    }

    private void ObserveFirstContextRendering(object? sender,EventArgs args)
    {
        CompositionTarget.Rendering -= ObserveFirstContextRendering;
        if (_contextSourceAssignedAt is long assigned)
            _reactionDiagnostic?.Write("composition",$"cause={_contextRenderingCause} sourceAge={Environment.TickCount64-assigned} event=render-pass-opportunity");
        _contextSourceAssignedAt=null;
    }

    private void StopReactions()
    {
        if (_reactionsClosed) return;
        _reactionsClosed = true;
        _reactionTimer.Stop();
        _historyPriorityTimer?.Stop();
        CompositionTarget.Rendering -= ObserveFirstContextRendering;
        if (_contextSourceAssignedAt.HasValue)
            _reactionDiagnostic?.Write("composition","first-render-pass-not-observed-before-stop");
        _contextSourceAssignedAt=null;
        _panels.MotionTrace = null;
        _reactions.MotionTrace = null;
        _reactionDiagnostic?.Dispose();
        _reactionTimer.Tick -= RenderReactions;
        SystemParameters.StaticPropertyChanged -= ReactionSystemSettingChanged;
        ResetWindowGaze();
        _cursorGaze.Reset();
        _reactions.Stop();
    }
}
