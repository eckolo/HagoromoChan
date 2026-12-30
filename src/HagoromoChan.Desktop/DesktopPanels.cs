using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using HagoromoChan.Contracts;

namespace HagoromoChan.Desktop;

// Independently requested panels share a transparent conversation surface.
// Stable native bounds and retained history cards avoid recreating the visible stack.
internal sealed partial class DesktopPanels
{
    private const double NavHeight = 44;
    private const double NavWidth = 186;
    private const double Gap = 6;
    private const double DraftAttachmentRowHeight = 24;
    private string[] _draftAttachmentNames = [];
    private const double HistoryAttachmentRowHeight = 26;
    private const double HistoryAttachmentPreviewHeight = 120;
    private bool _attachmentPreviewPumpRunning;
    private const double IdleSurfaceOpacity = .78;
    // Normal paper transmits a small amount of desktop light independently of
    // the existing inactivity fade (which controls the entire presented card).
    private const byte ConversationPaperAlpha = 230;
    private static readonly Brush Ink = ColorBrush(0x342D2A);
    private static readonly Brush Gold = ColorBrush(0xCFA76A);
    // These two mutable brushes belong to one panel set. Retained cards and
    // probes share them; a settings change invalidates only their paint.
    private readonly SolidColorBrush _assistantPaper = ColorBrush(0xFFF7E5, ConversationPaperAlpha);
    private readonly SolidColorBrush _userPaper = ColorBrush(0xF1F3E9, ConversationPaperAlpha);
    private static readonly Brush ActionPaper = ColorBrush(0xEBDDC4);
    private static readonly Brush Dark = ColorBrush(0x263343);
    private static readonly Brush White = ColorBrush(0xF0F3F7);
    private readonly Window _owner;
    private readonly Window[] _windows;
    private readonly HashSet<Window> _requested = [];
    private readonly HashSet<Window> _hooked = [];
    private readonly NativeConversationLayout _conversationRoot = new() { ClipToBounds = true };
    private readonly NativeHistoryStack _historyStack = new();
    private readonly ScrollBar _historyScrollBar = new() { Orientation = Orientation.Vertical, Focusable = false,
        Visibility = Visibility.Hidden, Width = NativeConversationLayout.HistoryOverlayWidth, MinWidth = 0, MinHeight = 0,
        OverridesDefaultStyle = true, Minimum = 0, SmallChange = 48, LargeChange = 48 };
    private bool _updatingHistoryScrollBar, _historyThumbDragActive;
    private HistoryCard? _historyScrollBarCard;
    private TextBoxBase? _historyScrollBarBody;
    private readonly DockPanel _composerBody = new();
    private readonly StackPanel _draftAttachmentRows = new();
    private readonly ScrollViewer _draftAttachmentList = new()
    {
        Visibility = Visibility.Collapsed,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    private readonly TextBlock _draftPageLabel = Label("", 12);
    private readonly Button _draftPrevious = ActionButton("↑");
    private readonly Button _draftNext = ActionButton("↓");
    private readonly RepeatButton _older = Repeat("↑");
    private readonly RepeatButton _newer = Repeat("↓");
    private readonly Border _navFrame;
    private readonly Button _historyMode = SymbolButton("▣", "スレッド一覧");
    private readonly Button _bookmarkMode = SymbolButton("☆", "ブックマークを表示");
    private readonly Button _composerLeadingAction = SymbolButton("↪", "返信先に設定");
    private readonly Button _composerTitle = SymbolButton("", "新規");
    private readonly TextBlock _composerTitleText = Label("", 13);
    private readonly DockPanel _composerTitleBar = new() { Height = 28, Margin = new Thickness(0, 0, 0, 4) };
    private readonly Dictionary<string, (FrameworkElement Element, HistoryRow Row, int LocalYear)> _threadCards = new(StringComparer.Ordinal);
    private readonly ConversationDrafts _drafts = new();
    private readonly Dictionary<string, string> _knownThreadTitles = new(StringComparer.Ordinal);
    private bool _chronological;
    private string? _openedThread;
    private string? _returnAnchor;
    private bool _openAtProtectedRange;
    // An individual list card opens a detail page whose final visible row is
    // that exact message. This is a view cursor, not history reordering.
    private string? _detailEndAnchor;
    private string? _pinnedHistoryAnchor;
    private string? _expandedHistoryCard;
    private string? _lastPresentedAcceptance;
    private long _conversationIntent;

    // The version describes deliberate operations, never a passive redraw or
    // background reception. Keep the view in the snapshot as well in case a
    // projection invalidates a detail while the relay is accepting a send.
    internal readonly record struct SendPresentation(long Intent, string? ThreadId, bool Chronological);
    internal SendPresentation CaptureSendPresentation() =>
        new(_conversationIntent, _openedThread, _chronological);
    private HistoryRow[] _renderedRows = [];
    private readonly TextBlock _historyUnavailable = Label("入力を閉じると履歴を表示できます。", 12);
    private readonly StackPanel _statusContent = new();
    private readonly Action<IReadOnlyList<string>> _markRead;
    private bool _activatingComposer;
    private bool _attached;
    private bool _closing;
    private bool _arranging;
    private bool _arrangeQueued;
    private bool _historyDisplayCommitQueued;
    private ConversationVisibility _visibility;
    private bool _composing;
    private bool _assigningDraft;
    private string _draft = "";
    private ThreadDestination? _displayedDraftDestination;
    private int _wheelRemainder;
    private ChatMessage[] _allMessages = [];
    private HistoryRow[] _history = [];
    private Dictionary<string, ChatMessage> _historyById = new(StringComparer.Ordinal);
    private HashSet<string> _unread = new(StringComparer.Ordinal);
    private string? _anchorId;
    private UnreadPlacement? _unreadPlacement;
    private readonly record struct UnreadPlacement(string OldestId, string? VisibleAnchor, HashSet<string> Unread);
    private double _historyMaximum;
    private OverlaySide _side = OverlaySide.Right;
    private readonly List<string> _renderedKeys = [];
    private readonly Dictionary<string, HistoryCard> _liveHistory = new(StringComparer.Ordinal);
    private readonly HistoryPresentation _historyPresentation = new();
    private readonly HistoryIdlePresentation _historyIdle = new();
    private readonly HistoryCardClickTracker _historyCardClicks = new();
    private bool _recordingCardPointerInput;
    private readonly DispatcherTimer _historyIdleTimer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(500) };
    private long _historyIdleSince = TimeProvider.System.GetTimestamp();
    private int _historyProtectedStart;
    private int _renderedHistoryStart;
    private int _composerIdleHolds;
    private bool _composerDragActive;
    private readonly Dictionary<string, (string Text, HistoryBodyMeasurement Measurement)> _historyMeasurements = new(StringComparer.Ordinal);
    private HashSet<string> _displayedHistory = new(StringComparer.Ordinal);
    // Raw view is local to one continuous display of a history card. It
    // survives remeasuring/recreating the card, but not leaving history.
    private readonly HashSet<string> _historyImageOverrides = new(StringComparer.Ordinal);
    private readonly HashSet<string> _historySourceViews = new(StringComparer.Ordinal);
    private (double Width, double X, double Y, int Lines) _measurementKey;
    private (double Available, OverlaySide Side) _protectionBudget;
    private (double Width, double X, double Y, int Lines) _protectionMeasurementKey;
    private bool _historyProtectionDirty = true;
    private int _historyPreviewLines = HistoryPresentation.DefaultPreviewLines;
    private sealed record HistoryAttachmentPreview(MessageAttachment File, Image Image, TextBlock Feedback)
    {
        public bool Attempted { get; set; }
    }

    private sealed record HistoryCard(DockPanel Card, DockPanel Content, Button Read, Button Bookmark, TextBox Plain,
        Button Disclosure, Button Format, Button Back, TextBlock Metadata, TextBlock Header, Button HeaderAction, string Source)
    {
        public HistoryCardClickTracker.Target? Gesture { get; init; }
        public bool Collapsed { get; set; }
        public bool CloudBodyUnavailable { get; init; }
        public TextBlock? CloudSubtitle { get; init; }
        public Button? AttachmentDisclosure { get; init; }
        public UniformGrid? AttachmentStrip { get; init; }
        public IReadOnlyList<HistoryAttachmentPreview> AttachmentPreviews { get; init; } = [];
        public IReadOnlyList<MessageAttachment> Attachments { get; init; } = [];
        public bool TriedFormatting { get; set; }
        public RichTextBox? Formatted { get; set; }
        public TextBoxBase Body => (TextBoxBase)Content.Children[Content.Children.Count - 1];
    }

    public void SetConversationPaperTransparency(bool enabled)
    {
        byte alpha = enabled ? ConversationPaperAlpha : byte.MaxValue;
        foreach (var paper in new[] { _assistantPaper, _userPaper })
        {
            var color = paper.Color;
            if (color.A == alpha) continue;
            color.A = alpha;
            paper.Color = color;
        }
    }

    public void SetHistoryAutoHideMinutes(int minutes)
    {
        if (_historyIdle.Minutes == HistoryIdlePresentation.NormalizeMinutes(minutes)) return;
        _historyIdle.Configure(minutes);
        RecordConversationInput(restart: true);
        UpdateHistoryIdleTimer();
        RequestArrange();
    }

    private void UpdateHistoryIdleTimer()
    {
        if (!_closing && ConversationOpen && _historyIdle.Minutes > 0)
            _historyIdleTimer.Start();
        else
            _historyIdleTimer.Stop();
    }

    internal void RecordConversationInput(bool restart = false)
    {
        if (!_recordingCardPointerInput) _historyCardClicks.Cancel();
        foreach (var summary in _threadCards.Values)
            if (summary.Element is Border { Child: ThreadSummaryButton button }) button.CancelPointer();
        _conversationIntent++;
        _historyIdleSince = TimeProvider.System.GetTimestamp();
        var before = _historyIdle.Stage;
        if (restart) _historyIdle.Restart();
        else _historyIdle.Interact();
        if (before != _historyIdle.Stage) RequestArrange();
        if (ComposerOpen) QueueHistoryDisplayCommit();
    }

    private void AdvanceHistoryIdle(TimeSpan elapsed)
    {
        // A captured selection or drag can keep the history's current rows,
        // but elapsed time still advances and the composer is evaluated separately.
        var bookmarkVisible = HasVisibleBookmark;
        var restored = bookmarkVisible && _historyIdle.ProtectVisibleBookmark();
        if (_historyIdle.Advance(elapsed, HistoryOpen && (_historyStack.IsMouseCaptureWithin || _historyScrollBar.IsMouseCaptureWithin || bookmarkVisible)) || restored)
        {
            var end = DetailEndIndex();
            if (_historyIdle.Stage == HistoryIdleStage.Hidden && end >= 0 && end < _historyProtectedStart)
                _detailEndAnchor = null;
            Arrange();
        }
    }

    private void RecordCardPointerInput(bool restart, bool preserve)
    {
        _recordingCardPointerInput = preserve;
        try { RecordConversationInput(restart); }
        finally { _recordingCardPointerInput = false; }
    }

    private void ComposerIdleProtectionChanged() => QueueHistoryDisplayCommit();

    private void SetHistoryCardOpacity(UIElement card, int index) =>
        PresentationOpacity.SetDimmed(card, _historyIdle.RowStage(index, _historyProtectedStart) == HistoryIdleStage.Dimmed,
            IdleSurfaceOpacity);

    private bool ComposerInteractionActive => ComposerOpen &&
        (_composing || _composerDragActive || _composerIdleHolds != 0 ||
         (Conversation.IsActive && _composerBody.IsKeyboardFocusWithin) ||
         _composerBubble is { IsMouseCaptureWithin: true });

    internal void HoldComposerIdle(bool hold)
    {
        _composerIdleHolds = hold ? _composerIdleHolds + 1 : Math.Max(0, _composerIdleHolds - 1);
        ComposerIdleProtectionChanged();
    }

    private void SetComposerDragActive(bool active)
    {
        if (_composerDragActive == active) return;
        _composerDragActive = active;
        ComposerIdleProtectionChanged();
    }

    private void UpdateComposerIdleDisplay()
    {
        if (!ComposerOpen || _composerBubble is not { Visibility: Visibility.Visible } composer)
            return;

        var offered = _historyStack.Children.Cast<UIElement>().Select((card, index) => (card, index))
            .Where(pair => _historyStack.Offers(pair.card))
            .Select(pair => _historyIdle.RowStage(_renderedHistoryStart + pair.index, _historyProtectedStart,
                HasVisibleBookmark && !_historyStack.IsMouseCaptureWithin));
        var stage = _historyIdle.ComposerStage(
            ComposerInteractionActive || _draft.Length != 0 || _draftAttachmentNames.Length != 0,
            HistoryOpen && _history.Length != 0, offered);
        if (stage == HistoryIdleStage.Hidden)
        {
            SetConversation(_visibility with { Input = false }, false);
            return;
        }
        PresentationOpacity.SetDimmed(composer, stage == HistoryIdleStage.Dimmed, IdleSurfaceOpacity);
    }

    public void SetHistoryPreviewLines(int lines)
    {
        var normalized = HistoryPresentation.NormalizePreviewLines(lines);
        if (_historyPreviewLines == normalized) return;
        _historyPreviewLines = normalized;
        _historyProtectionDirty = true;
        RequestArrange();
    }
    private DockPanel? _composerBubble;

    public Window Conversation { get; }
    public Window Status { get; }
    public bool ConversationOpen => _visibility.Any;
    public bool ComposerOpen => _visibility.Input;
    public bool HistoryOpen => _visibility.History;
    public bool StatusNeedsAlternateAccess => Wants(Status) && !Status.IsVisible;
    public string DraftText => _draft;
    public ThreadDestination DraftDestination => _drafts.Destination;
    public event Action? VisibilityChanged;
    public event Action? DraftChanged;

    public TextBox MessageInput { get; } = BodyBox();
    public Button SendButton { get; } = ActionButton("➤");
    internal UIElement AttachmentDropTarget => _composerBody;
    internal Button AttachButton { get; } = AttachmentIconButton("\uE723", "ファイルを添付");
    public TextBlock SendFeedbackText { get; } = Label("", 12);
    public TextBlock ConnectionText { get; } = Label("接続を確認しています", 12);
    internal TextBlock ConnectionWaitIcon { get; } = Label("◷", 16);
    private ConnectionStatusPresentation _connectionPresentation = ConnectionStatusPresentation.Create(
        null, false, false, null, "", 0, false, "", "", false, false, null, null);
    internal string ConnectionStatusDescription => _connectionPresentation.Connection;
    internal string StatusCopyText => _connectionPresentation.CopyText;
    public Ellipse ConnectionIndicator { get; } = new()
    {
        Width = 7, Height = 7, Fill = ColorBrush(0xD9BB7A), Margin = new Thickness(0, 0, 6, 0)
    };
    public TextBlock QueueText { get; } = Label("", 12);
    public TextBlock ConnectionErrorText { get; } = Label("", 12);
    public TextBlock StatusDetail { get; } = Label("", 12);
    public TextBlock CloudStatus { get; } = Label("", 12);
    public TextBlock RuntimeSummary { get; } = Label("", 12);
    public TextBlock RuntimeDetail { get; } = Label("", 12);
    public Button RuntimeToggleButton { get; } = SymbolButton(DisclosureStateGlyph(false), "接続状態の詳細を開く");
    public Button RelayRetryButton { get; } = ActionButton("配信を再試行");
    public Button OpenInputButton { get; } = ActionButton("入力");
    public Button HistoryComposerButton { get; } = SymbolButton("💬", "話しかける");
    public Button UnreadButton { get; } = ActionButton("新着");

    public DesktopPanels(Window owner, Action dismissAll, Action openUnread, Action<IReadOnlyList<string>> markRead, Action openComposer)
    {
        _owner = owner;
        _markRead = markRead;

        _composerLeadingAction.Width = 42;
        _composerLeadingAction.Height = 28;
        _composerLeadingAction.IsEnabled = false;
        _composerLeadingAction.Click += (_, _) =>
        {
            if (_composing) return;
            if (_openedThread is not null) NavigateThreadTitle(null, showHistory: true);
            else if (!MessageInput.IsReadOnly)
            {
                RecordConversationInput();
                _drafts.Observe(VisibleThreadCandidate());
                _drafts.Toggle();
                RefreshDraftSurface();
            }
        };
        DockPanel.SetDock(_composerLeadingAction, Dock.Left);
        _composerTitleBar.Children.Add(_composerLeadingAction);
        _composerCloudMetadata.TextTrimming = TextTrimming.CharacterEllipsis;
        _composerCloudMetadata.TextWrapping = TextWrapping.NoWrap;
        _composerCloudMetadata.Height = BubbleLayout.CloudMetadataHeight;
        _composerCloudMetadata.VerticalAlignment = VerticalAlignment.Center;
        _composerCloudMetadata.Visibility = Visibility.Collapsed;
        _composerTitle.Click += (_, _) => NavigateThreadTitle(ComposerThreadLabelTarget, showHistory: true);
        _composerTitleText.TextTrimming = TextTrimming.CharacterEllipsis;
        _composerTitleText.TextWrapping = TextWrapping.NoWrap;
        _composerTitleText.FontWeight = FontWeights.SemiBold;
        _composerTitleText.VerticalAlignment = VerticalAlignment.Center;
        _composerTitle.Padding = new Thickness(8, 0, 8, 0);
        _composerTitle.Content = _composerTitleText;
        _composerTitle.Width = double.NaN;
        _composerTitle.MinWidth = 0;
        _composerTitle.Height = 28;
        _composerTitleBar.Children.Add(_composerTitle);
        DockPanel.SetDock(_composerCloudMetadata, Dock.Top);
        _composerBody.Children.Add(_composerCloudMetadata);
        DockPanel.SetDock(_composerTitleBar, Dock.Top);
        _composerBody.Children.Add(_composerTitleBar);

        MessageInput.IsReadOnly = false;
        // The editor must keep the whole draft. Validate the chosen transport before sending.
        MessageInput.MaxLength = 0;
        MessageInput.CaretBrush = Ink;
        System.Windows.Automation.AutomationProperties.SetName(MessageInput, "羽衣ちゃんへのメッセージ");
        MessageInput.TextChanged += EditorChanged;
        SendButton.IsEnabled = false;
        DescribeButton(SendButton, "送信（Ctrl+Enter）、Enterで改行");
        SendButton.Background = ColorBrush(0xCFDFC8);
        SendFeedbackText.Foreground = ColorBrush(0x8F4F2C);
        SendFeedbackText.Visibility = Visibility.Collapsed;
        SendFeedbackText.MaxHeight = 38;
        SendFeedbackText.TextTrimming = TextTrimming.CharacterEllipsis;
        DockPanel.SetDock(SendFeedbackText, Dock.Top);
        _composerBody.Children.Add(SendFeedbackText);
        var draftFooter = new Grid { Height = 34, Margin = new Thickness(0, 5, 0, 0) };
        AddColumns(draftFooter, 30, 30, -1, 84);
        DescribeButton(_draftPrevious, "下書きの前ページ");
        DescribeButton(_draftNext, "下書きの次ページ");
        _draftPrevious.Click += (_, _) => MoveDraft(-1);
        _draftNext.Click += (_, _) => MoveDraft(1);
        Put(draftFooter, _draftPrevious, 0);
        Put(draftFooter, _draftNext, 1);
        _draftPageLabel.VerticalAlignment = VerticalAlignment.Center;
        _draftPageLabel.Margin = new Thickness(5, 0, 0, 0);
        _draftPageLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        _draftPageLabel.ToolTip = "Enterで改行、Ctrl+Enterで送信。長い下書きは入力欄の中で移動できます。";
        Put(draftFooter, _draftPageLabel, 2);
        var sendActions = new DockPanel();
        DockPanel.SetDock(AttachButton, Dock.Left);
        AttachButton.MinWidth = 34;
        AttachButton.Padding = new Thickness(2, 0, 2, 0);
        AttachButton.Visibility = Visibility.Collapsed;
        DescribeButton(AttachButton, "添付ファイル");
        sendActions.Children.Add(AttachButton);
        sendActions.Children.Add(SendButton);
        Put(draftFooter, sendActions, 3);
        DockPanel.SetDock(draftFooter, Dock.Bottom);
        _composerBody.Children.Add(draftFooter);
        _draftAttachmentList.Content = _draftAttachmentRows;
        System.Windows.Automation.AutomationProperties.SetName(_draftAttachmentList, "送信前の添付ファイル一覧");
        DockPanel.SetDock(_draftAttachmentList, Dock.Bottom);
        _composerBody.Children.Add(_draftAttachmentList);
        _composerBody.Children.Add(MessageInput);
        MessageInput.MinHeight = 44;
        MessageInput.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) =>
        {
            var scrollable = MessageInput.ExtentHeight > MessageInput.ViewportHeight;
            _draftPrevious.IsEnabled = _draftNext.IsEnabled = scrollable;
            _draftPageLabel.Text = scrollable ? "入力欄をスクロール" : "Ctrl+Enter";
        }));

        DescribeButton(_older, "上へ：前の本文ページまたは発言");
        DescribeButton(_newer, "下へ：次の本文ページまたは発言");
        WireVerticalArrow(_older, -1);
        WireVerticalArrow(_newer, 1);
        var navigation = new UniformGrid { Rows = 1 };
        UpdateHistoryComposerShortcut();
        ToolTipService.SetShowOnDisabled(HistoryComposerButton, true);
        HistoryComposerButton.Click += (_, _) =>
        {
            if (HistoryOpen && !ComposerOpen) openComposer();
        };
        _historyMode.Click += (_, _) => ToggleHistoryMode();
        _bookmarkMode.Click += (_, _) => ToggleBookmarkView();
        foreach (var button in new ButtonBase[] { _older, _newer, _historyMode, _bookmarkMode, HistoryComposerButton })
        {
            button.Width = double.NaN;
            button.MinWidth = 0;
            button.Height = 30;
            button.Padding = new Thickness(0);
            button.FontSize = 17;
            button.FontFamily = new FontFamily("Segoe UI Symbol, Yu Gothic UI");
            button.Background = ColorBrush(0x415267);
            button.Foreground = White;
            navigation.Children.Add(button);
        }
        _navFrame = Frame(navigation, Dark, 4);
        _navFrame.BorderBrush = ColorBrush(0x53657A);
        _navFrame.Width = NavWidth;
        _navFrame.Height = NavHeight;
        _conversationRoot.History = _historyStack;
        _conversationRoot.Hint = _historyUnavailable;
        _conversationRoot.Navigation = _navFrame;
        _historyStack.AddHandler(ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler((_, e) => ConfirmHistoryBodyMovement(e)), true);
        _historyStack.AddHandler(ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler((_, _) => { UpdateHistoryArrows(); UpdateHistoryScrollBar(); }));
        _conversationRoot.Children.Add(_historyStack);
        _historyUnavailable.Visibility = Visibility.Collapsed;
        _conversationRoot.Children.Add(_historyUnavailable);
        _conversationRoot.Children.Add(_navFrame);
        _historyScrollBar.SetResourceReference(FrameworkElement.StyleProperty, "HistoryOverlayScrollBar");
        _conversationRoot.HistoryOverlay = _historyScrollBar;
        _conversationRoot.Children.Add(_historyScrollBar);
        Panel.SetZIndex(_historyScrollBar, 10);
        _historyScrollBar.ValueChanged += (_, e) => { if (!_updatingHistoryScrollBar) SeekHistoryScrollBar(e.NewValue); };
        _historyScrollBar.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, e) =>
        {
            if (e.OriginalSource is Thumb && _historyScrollBar.IsMouseCaptureWithin)
                _historyThumbDragActive = true;
        }), true);
        _historyScrollBar.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
            _historyThumbDragActive = false), true);
        _historyScrollBar.LostMouseCapture += (_, _) =>
        {
            _historyThumbDragActive = false;
            UpdateHistoryScrollBar();
        };
        _conversationRoot.VerticalAlignment = VerticalAlignment.Bottom;
        Conversation = Surface("会話", _conversationRoot, dismissAll);
        _historyIdleTimer.Tick += (_, _) =>
        {
            if (_closing || !ConversationOpen || !Conversation.IsVisible) return;
            AdvanceHistoryIdle(TimeProvider.System.GetElapsedTime(_historyIdleSince));
        };
        _composerBody.IsKeyboardFocusWithinChanged += (_, _) => ComposerIdleProtectionChanged();
        Conversation.Deactivated += (_, _) => ComposerIdleProtectionChanged();
        Conversation.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (ThreadShortcutDirection(e) == 0) RecordConversationInput();
        }), true);
        Conversation.AddHandler(Mouse.GotMouseCaptureEvent, new MouseEventHandler((_, _) => ComposerIdleProtectionChanged()), true);
        Conversation.AddHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler((_, _) => ComposerIdleProtectionChanged()), true);
        Conversation.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler((_, _) =>
        {
            if (_historyStack.IsMouseCaptureWithin || _composerBody.IsMouseCaptureWithin)
                RecordCardPointerInput(restart: false, preserve: true);
        }), true);
        _composerBody.PreviewDragEnter += (_, e) => SetComposerDragActive(e.Data.GetDataPresent(DataFormats.FileDrop, false));
        _composerBody.PreviewDragOver += (_, e) => SetComposerDragActive(e.Data.GetDataPresent(DataFormats.FileDrop, false));
        _composerBody.PreviewDragLeave += (_, _) => SetComposerDragActive(false);
        _composerBody.PreviewDrop += (_, _) => SetComposerDragActive(false);
        Conversation.PreviewMouseDown += (_, e) =>
        {
            var possibleHistory = e.ChangedButton is MouseButton.Left or MouseButton.XButton1 or MouseButton.XButton2 &&
                Keyboard.Modifiers == ModifierKeys.None && IsHistoryPointerCandidate(e.OriginalSource as DependencyObject);
            ResetWheelJourneyCore(preserveHistoryEvidence: possibleHistory);
            if (possibleHistory) CancelPendingHistoryMovement();
            // Continue from the first still-visible row when the user resumes
            // operating the view. Earlier rows still require normal scrolling.
            var preserve = _historyCardClicks.ContinuesPending(e.OriginalSource, e.ChangedButton, e.ClickCount, Keyboard.Modifiers, e.GetPosition);
            var first = AnchorPosition();
            if (_historyIdle.Stage == HistoryIdleStage.Hidden && first >= 0 && first < _history.Length)
            {
                _anchorId = _history[first].Id;
                RecordCardPointerInput(restart: true, preserve);
            }
            else RecordCardPointerInput(restart: false, preserve);
        };
        _historyStack.LayoutUpdated += (_, _) =>
        {
            ConfirmHistoryCardMovement();
            ConfirmHistoryBodyMovement();
            QueueHistoryDisplayCommit();
            UpdateHistoryArrows();
            UpdateHistoryScrollBar();
        };
        Conversation.Activated += (_, _) =>
        {
            ComposerIdleProtectionChanged();
            if (!_activatingComposer && HistoryOpen)
                QueueHistoryRead(HistoryReadGesture.Activation, [], ignoreComposerFocus: false);
        };
        Conversation.AddHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler((_, e) =>
        {
            if (!e.Handled) _historyCardClicks.Cancel();
            HandleConversationShortcutWheel(e);
        }), true);

        var connectionRow = new DockPanel();
        DockPanel.SetDock(ConnectionIndicator, Dock.Left);
        connectionRow.Children.Add(ConnectionIndicator);
        ConnectionWaitIcon.Foreground = White;
        ConnectionWaitIcon.Margin = new Thickness(0, 0, 4, 0);
        ConnectionWaitIcon.VerticalAlignment = VerticalAlignment.Center;
        ConnectionWaitIcon.Visibility = Visibility.Collapsed;
        ConnectionWaitIcon.ToolTip = "通信待ちがあります（詳細で内訳を表示）";
        System.Windows.Automation.AutomationProperties.SetName(ConnectionWaitIcon, "通信待ち");
        DockPanel.SetDock(ConnectionWaitIcon, Dock.Left);
        connectionRow.Children.Add(ConnectionWaitIcon);
        ConnectionText.Visibility = Visibility.Collapsed;
        QueueText.Visibility = Visibility.Collapsed;
        ConnectionErrorText.Visibility = Visibility.Collapsed;
        StatusDetail.Visibility = Visibility.Collapsed;
        connectionRow.Children.Add(ConnectionText);
        foreach (var label in new[] { ConnectionText, QueueText, ConnectionErrorText, StatusDetail })
        {
            label.Foreground = White;
            // The observation supplies short rows. Wrap them at the
            // actual window width instead of clipping after two lines.
            label.MaxHeight = double.PositiveInfinity;
            label.TextWrapping = TextWrapping.Wrap;
            label.TextTrimming = TextTrimming.None;
        }
        // Detailed counts may span more than two lines (e.g. when an
        // additional observed sender supplies outcome diagnostics).
        QueueText.MaxHeight = double.PositiveInfinity;
        _statusContent.Children.Add(connectionRow);
        _statusContent.Children.Add(QueueText);
        _statusContent.Children.Add(ConnectionErrorText);
        _statusContent.Children.Add(StatusDetail);
        CloudStatus.Foreground = White;
        CloudStatus.Visibility = Visibility.Collapsed;
        CloudStatus.TextWrapping = TextWrapping.Wrap;
        _statusContent.Children.Add(CloudStatus);
        var actions = new WrapPanel();
        RelayRetryButton.Visibility = Visibility.Collapsed;
        UnreadButton.Visibility = Visibility.Collapsed;
        OpenInputButton.Visibility = Visibility.Collapsed;
        OpenInputButton.Click += (_, _) => openComposer();
        UnreadButton.Click += (_, _) => openUnread();
        actions.Children.Add(RelayRetryButton);
        actions.Children.Add(OpenInputButton);
        actions.Children.Add(UnreadButton);
        actions.Children.Add(RuntimeToggleButton);
        actions.Children.Add(SymbolButton("⧉", "状態の詳細をコピー", CopyStatus));
        _statusContent.Children.Add(actions);
        // Keep the disclosure above its body, as in a history card.
        RuntimeSummary.Foreground = White;
        RuntimeSummary.Visibility = Visibility.Collapsed;
        _statusContent.Children.Add(RuntimeSummary);
        RuntimeDetail.Foreground = White;
        RuntimeDetail.Visibility = Visibility.Collapsed;
        _statusContent.Children.Add(RuntimeDetail);
        Status = Surface("通知・状態", Frame(_statusContent, Dark, 8), () => SetVisible(Status!, false));
        _windows = [Conversation, Status];
        RefreshBookmarkButton();
    }

    public void Attach()
    {
        foreach (var window in _windows)
        {
            window.Owner = _owner;
            window.Topmost = _owner.Topmost;
        }
        _attached = true;
        Arrange();
    }

    private bool _historyReadMaskedByRetreat;

    internal bool HasConversationVisibleForRetreat => Conversation.IsVisible &&
        ((ComposerOpen && _composerBubble is { IsVisible: true, IsArrangeValid: true, ActualWidth: > 0, ActualHeight: > 0 }) ||
         (HistoryOpen && _renderedRows.Any(row =>
         {
             var card = row.IsSummary
                 ? _threadCards.GetValueOrDefault(row.Id).Element
                 : _liveHistory.GetValueOrDefault(row.Id)?.Card;
             return card is not null && IsLaidOutHistoryCard(card);
         })));

    internal void SetHistoryReadMaskedByRetreat(bool masked)
    {
        _historyReadMaskedByRetreat = masked;
        if (masked) ResetHistoryMovementEvidence();
    }

    public bool Wants(Window window) => _requested.Contains(window);

    public (double X, double Y) UnreadDirection(ScreenRect mascot)
    {
        // Only retained, currently displayed cards are candidates. The transparent history
        // window spans most of the work area, so its centre is not the bubble's position.
        FrameworkElement? target = null;
        if (Conversation.IsVisible && HistoryOpen)
        {
            foreach (var key in _renderedKeys)
                if (_unread.Contains(key) && _liveHistory.TryGetValue(key, out var entry)
                    && IsLaidOutHistoryCard(entry.Card))
                {
                    target = entry.Card;
                    break;
                }
        }
        if (target is null && Status.IsVisible && UnreadButton.IsVisible && UnreadButton.IsArrangeValid)
            target = UnreadButton;
        if (target is null || target.ActualWidth <= 0 || target.ActualHeight <= 0
            || PresentationSource.FromVisual(target) is null)
            return default;

        var point = target.PointToScreen(new Point(target.ActualWidth * .5, target.ActualHeight * .5));
        var dx = point.X - (mascot.X + mascot.Width * .5);
        var dy = point.Y - (mascot.Y + mascot.Height * .25);
        var length = double.Hypot(dx, dy);
        return length >= 1 ? (dx / length, dy / length) : default;
    }

    public void SetVisible(Window window, bool visible)
    {
        if (_closing) return;
        var changed = visible ? _requested.Add(window) : _requested.Remove(window);
        if (changed)
        {
            Arrange();
            VisibilityChanged?.Invoke();
        }
    }

    public void HideSurfaces()
    {
        OwnedWheelCanceled?.Invoke();
        _conversationIntent++;
        _requested.Clear();
        LeaveHistoryDisplay();
        _visibility = default;
        RefreshBookmarkButton();
        _composerDragActive = false;
        UpdateHistoryIdleTimer();
        _wheelRemainder = 0;
        foreach (var window in _windows)
            HideIfVisible(window);
        VisibilityChanged?.Invoke();
    }

    private void SetConversation(ConversationVisibility visibility, bool activate, string? messageId = null, bool deliberate = false)
    {
        if (_closing) return;
        // Preserve an active IME composition when toggling only the input.
        if (_composing && ComposerOpen && !visibility.Input) return;
        var wasOpen = ConversationOpen;
        if (deliberate)
        {
            OwnedWheelCanceled?.Invoke();
            RecordConversationInput(restart: visibility.History && (!HistoryOpen || messageId is not null));
        }
        if (messageId is not null)
        {
            _detailEndAnchor = null;
            _expandedHistoryCard = null;
            _anchorId = messageId;
            _pinnedHistoryAnchor = _unreadPlacement is not null ? messageId : null;
        }
        else if (visibility.History && (!wasOpen || _anchorId is null))
            SetLatestAnchor();

        if (_visibility != visibility || messageId is not null) ResetHistoryMovementEvidence();
        if (HistoryOpen && !visibility.History) LeaveHistoryDisplay();
        _visibility = visibility;
        RefreshBookmarkButton();
        if (!visibility.Input) _composerDragActive = false;
        UpdateHistoryIdleTimer();
        if (visibility.Any) _requested.Add(Conversation);
        else _requested.Remove(Conversation);
        Arrange();
        VisibilityChanged?.Invoke();
        if (activate && !_historyReadMaskedByRetreat && ComposerOpen && Conversation.IsVisible)
        {
            _activatingComposer = true;
            try
            {
                Conversation.Activate();
                MessageInput.Focus();
            }
            finally { _activatingComposer = false; }
        }
    }

    public void OpenBoth() => SetConversation(new ConversationVisibility(true, true), true, deliberate: true);

    public void ToggleInput() => SetConversation(_visibility.ToggleInput(), !ComposerOpen, deliberate: true);

    public void ToggleHistory() => SetConversation(_visibility.ToggleHistory(), false, deliberate: true);

    public void FocusInput() => SetConversation(_visibility with { Input = true }, true, deliberate: true);

    public void CloseComposer() => SetConversation(_visibility with { Input = false }, false, deliberate: true);

    // Receiving a reply opens history, never forces the input open or closed.
    public void ShowMessage(string id) => PresentMessage(id, deliberate: false);

    private void PresentMessage(string id, bool deliberate)
    {
        if (BookmarkViewOpen && !deliberate) return; // a passive receive does not replace the bookmark view
        _historyPresentation.Expand(id);
        // New unread messages are present in the grouped projection. If a
        // different thread is open, do not replace it on a passive receive.
        var shown = _history.Any(row => row.Id == id);
        SetConversation(_visibility with { History = true }, false, shown ? id : null, deliberate);
    }

    // Explicit navigation by identity follows the actual current membership;
    // a passive notification continues to use ShowMessage without switching topics.
    public void RevealMessage(string id)
    {
        if (_composing || !_historyById.TryGetValue(id, out var message)) return;
        if (BookmarkViewOpen) ReturnFromBookmarks();
        if (!_history.Any(row => row.Id == id) && message.Thread is { } membership)
            OpenThread(membership.ThreadId);
        PresentMessage(id, deliberate: true);
    }

    public void OpenUnread()
    {
        if (_closing || _composing || CombinedUnreadCount == 0) return;
        if (BookmarkViewOpen) ReturnFromBookmarks();
        // Preserve the current thread preference, then compare actual
        // original timestamps including persisted positions outside the
        // current window. No placeholder gets a message ID or read receipt.
        var visible = _openedThread is not null
            ? _history.FirstOrDefault(row => _unread.Contains(row.Id))?.Message
            : null;
        var hidden = _cloudUnreadOutsideRange.Where(item => item.ThreadId == _openedThread)
            .OrderBy(item => item.OldestCreatedAt).FirstOrDefault();
        if (visible is null && hidden is null)
        {
            visible = (_cloudThreads.Length == 0 ? _allMessages.AsEnumerable() :
                _historyById.Values.OrderBy(m => m.CreatedAt).ThenBy(m => m.Sequence))
                .FirstOrDefault(m => _unread.Contains(m.Id));
            hidden = _cloudUnreadOutsideRange.OrderBy(item => item.OldestCreatedAt)
                .ThenBy(item => item.ThreadId, StringComparer.Ordinal).FirstOrDefault();
        }
        if (hidden is not null && (visible is null || hidden.OldestCreatedAt < visible.CreatedAt))
            OpenCloudUnreadOutsideRange(hidden);
        else if (visible is not null) OpenUnreadMessage(visible.Id);
    }

    private void OpenUnreadMessage(string id)
    {
        if (!_historyById.ContainsKey(id)) return;
        if (_openedThread is not null && !_history.Any(row => row.Id == id))
        {
            if (_composing) return;
            ProjectThreadList();
        }
        var visibleAnchor = HistoryOpen && _anchorId is { } anchor &&
            _liveHistory.TryGetValue(anchor, out var previous) && _historyStack.Offers(previous.Card)
            ? anchor : null;
        _unreadPlacement = new UnreadPlacement(id, visibleAnchor, new HashSet<string>(_unread, StringComparer.Ordinal));
        _historyProtectionDirty = true;
        try { PresentMessage(id, deliberate: true); }
        finally { _unreadPlacement = null; }

        if (!HistoryOpen || !Conversation.IsVisible) return;
        Conversation.UpdateLayout();
        // The native layout is authoritative. If a monitor/DPI transition
        // changed the offered budget, never leave the requested card hidden.
        if ((!_liveHistory.TryGetValue(id, out var oldest) || !_historyStack.Offers(oldest.Card)) && _anchorId != id)
        {
            _anchorId = id;
            Arrange();
            Conversation.UpdateLayout();
        }
        if (!_liveHistory.TryGetValue(id, out oldest) || !_historyStack.Offers(oldest.Card))
            return;
        // This action locates an unread card. Do not focus/activate history
        // here, since that is a separate read gesture.
        oldest.Body.ScrollToHome();
    }

    public void CopyStatus() => Copy(StatusCopyText);

    internal void ApplyConnectionStatus(ConnectionStatusPresentation view, bool expanded, bool retrying)
    {
        _connectionPresentation = view;
        ConnectionText.Text = view.ConnectionDisplay;
        ConnectionText.ToolTip = view.Connection;
        ConnectionText.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        var indicator = view.LocallySubscribed ? Color.FromRgb(168, 217, 198) : Color.FromRgb(217, 187, 122);
        if (ConnectionIndicator.Fill is not SolidColorBrush brush || brush.Color != indicator)
            ConnectionIndicator.Fill = new SolidColorBrush(indicator);
        ConnectionIndicator.ToolTip = view.Connection;
        System.Windows.Automation.AutomationProperties.SetName(ConnectionIndicator, view.Connection);
        ConnectionWaitIcon.Visibility = view.Waiting ? Visibility.Visible : Visibility.Collapsed;
        QueueText.Text = view.QueueDisplay;
        QueueText.ToolTip = view.Queue;
        QueueText.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ConnectionErrorText.Text = view.ErrorDisplay;
        ConnectionErrorText.ToolTip = view.Error;
        ConnectionErrorText.Visibility = string.IsNullOrWhiteSpace(view.Error) ? Visibility.Collapsed : Visibility.Visible;
        StatusDetail.Text = view.WarningDisplay;
        StatusDetail.ToolTip = view.Warnings;
        StatusDetail.Visibility = string.IsNullOrWhiteSpace(view.WarningDisplay) ? Visibility.Collapsed : Visibility.Visible;
        CloudStatus.Text = expanded ? view.CloudDisplayDetails : view.CloudDisplaySummary;
        CloudStatus.ToolTip = view.CloudDetails;
        CloudStatus.Visibility = string.IsNullOrWhiteSpace(CloudStatus.Text) ? Visibility.Collapsed : Visibility.Visible;
        UnreadButton.Content = $"新着 {view.Unread}";
        UnreadButton.Visibility = view.Unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenInputButton.Visibility = view.OpenInput ? Visibility.Visible : Visibility.Collapsed;
        RelayRetryButton.Visibility = view.RetryAvailable ? Visibility.Visible : Visibility.Collapsed;
        RelayRetryButton.IsEnabled = !retrying;
        SetRuntimeDetails(expanded, view.RuntimeDisplayDetails, view.RuntimeSummary);
        RuntimeDetail.ToolTip = view.RuntimeDetails;
        RuntimeSummary.ToolTip = view.RuntimeDetails;
    }

    public void SetRuntimeDetails(bool expanded, string text, string summary)
    {
        RuntimeSummary.Text = summary;
        RuntimeSummary.Visibility = !expanded && summary.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        RuntimeDetail.Text = text;
        RuntimeDetail.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        RuntimeToggleButton.Content = DisclosureStateGlyph(expanded);
        DescribeButton(RuntimeToggleButton, expanded ? "接続状態の詳細を閉じる" : "接続状態の詳細を開く");
    }

    public void UpdateHistory(IReadOnlyList<ChatMessage> messages, IEnumerable<string> unread)
    {
        var unreadSet = unread.ToHashSet(StringComparer.Ordinal);
        if (_allMessages.SequenceEqual(messages) && _dotUnread.SetEquals(unreadSet))
            return;
        _allMessages = messages.ToArray();
        _dotUnread = unreadSet;
        ReprojectCombinedHistory();
    }

    private void ProjectHistory()
    {
        var previousProjection = _history;
        var previousThread = _movementProjectionThread;
        var previousMode = _movementProjectionMode;
        // An already displayed marked row may have been visible in the unread
        // suffix even when the elapsed ordinary stage was Hidden. Preserve it
        // across a projection change without moving the actual idle clock.
        if (HasVisibleBookmark) _historyIdle.ProtectVisibleBookmark();
        var previous = _history.FirstOrDefault(row => row.Id == _anchorId);
        if (_openedThread is not null && !ContainsThread(_openedThread))
        {
            _openedThread = null;
            _detailEndAnchor = null;
            _anchorId = _returnAnchor;
        }
        _history = BookmarkViewOpen
            ? ConversationHistory.Bookmarked(_allMessages, _bookmarks, _cloudThreads, _cloudHistory, _cloudBookmarkHistory)
            : ConversationHistory.Project(_allMessages, _unread, _chronological, _openedThread, _cloudThreads,
                _cloudHistory, _cloudUnreadOutsideRange, _bookmarks, _cloudBookmarkHistory);
        _movementProjectionThread = _openedThread;
        _movementProjectionMode = (_chronological, BookmarkViewOpen);
        if (previousThread != _movementProjectionThread || previousMode != _movementProjectionMode ||
            !previousProjection.Select(row => row.Id).SequenceEqual(_history.Select(row => row.Id)))
        {
            ++_movementProjectionVersion;
            if (_presentationChangeDepth > 0) CancelPendingHistoryMovement();
            else ResetHistoryMovementEvidence("external-projection");
        }
        // Read/unread or status-only re-projection with identical ordered IDs
        // must not erase a genuine wheel episode. Body identity and actual
        // extent/viewport are checked again on confirmation.
        if (_detailEndAnchor is { } selected && !_history.Any(row => row.Id == selected && row.ThreadId == _openedThread))
            _detailEndAnchor = null;
        _historyProtectedStart = HistoryIdlePresentation.ProtectedStart(_history, _unread);
        // A moved final message can empty the source while a draft still
        // targets it. Its label must not fall back to “new” or change routing.
        foreach (var group in _allMessages.Where(m => m.Thread is not null).GroupBy(m => m.Thread!.ThreadId))
        {
            var title = group.OrderByDescending(m => m.Sequence).Select(m => m.ThreadTitle)
                .FirstOrDefault(t => !string.IsNullOrEmpty(t));
            if (title is not null) _knownThreadTitles[group.Key] = title;
        }
        RefreshThreadChrome();
        _historyMode.Content = BookmarkViewOpen || _openedThread is not null ? "‹" : _chronological ? "☰" : "▣";
        DescribeButton(_historyMode, BookmarkViewOpen ? "元の履歴へ戻る" : _openedThread is not null ? "スレッド一覧に戻る"
            : _chronological ? "スレッド一覧へ切り替える" : "時系列表示へ切り替える");
        if (!_history.Any(r => r.Id == _anchorId))
        {
            var threadId = previous?.ThreadId ?? (_anchorId is { } anchor &&
                anchor.StartsWith("thread:", StringComparison.Ordinal) ? anchor["thread:".Length..] :
                _anchorId is { } messageId ? _historyById.GetValueOrDefault(messageId)?.Thread?.ThreadId : null);
            var replacement = threadId is null ? null : _history.FirstOrDefault(row => row.ThreadId == threadId);
            _anchorId = replacement?.Id ?? _history.LastOrDefault()?.Id;
        }
        _historyProtectionDirty = true;
        RefreshBookmarkButton();
    }

    private void NavigateThreadTitle(string? threadId, bool showHistory = false)
    {
        using var observation = BeginUserPresentationChange();
        if (_composing) return;
        if (BookmarkViewOpen) { ReturnFromBookmarks(); return; }
        if (_openedThread is not null)
        {
            CloseThread();
            if (showHistory && !HistoryOpen) SetConversation(_visibility with { History = true }, false);
        }
        else if (threadId is not null && ContainsThread(threadId))
            OpenThread(threadId, showHistory: showHistory);
    }

    private void OpenThread(string id, bool showHistory = false, string? detailEnd = null)
    {
        if (_composing) return;
        // An explicit entry from bookmarks is not the return operation.
        // Restore the underlying projection without publishing it or queuing
        // its old scroll offsets. Even the same thread must honor detailEnd.
        var fromBookmarks = BookmarkViewOpen;
        if (fromBookmarks) RestoreBookmarkReturn();
        if (_openedThread == id && !fromBookmarks) return;
        RecordConversationInput(restart: true);
        EnterThread(id, _openedThread is null ? _anchorId : _returnAnchor);
        // An optional display target is valid only in the current normal
        // detail projection. Cache-only rows never become paging windows.
        // Missing target is exactly the summary/latest path, with no deferred jump.
        if (detailEnd is not null && _history.Any(row => row.Id == detailEnd && row.ThreadId == id && row.Message is not null))
            ArrangeDetailAtEnd(detailEnd, showHistory);
        else ArrangeHistoryAtRecentRange(showHistory);
        QueueHistoryRead(HistoryReadGesture.ThreadOpen, [], ignoreComposerFocus: true);
        RequestCloudHistory(id, older: false, userInitiated: true);
        VisibilityChanged?.Invoke();
    }

    private void EnterThread(string id, string? returnAnchor)
    {
        _detailEndAnchor = null;
        _returnAnchor = returnAnchor;
        _openedThread = id;
        _anchorId = null;
        // A send may lock editing, but never allows a visible thread to have
        // a different next destination. A retry uses the immutable pending request.
        _drafts.Observe(id, explicitOpen: true);
        ProjectHistory();
        RefreshDraftSurface();
    }

    private void ArrangeDetailAtEnd(string id, bool showHistory)
    {
        if (showHistory && !HistoryOpen)
            SetConversation(_visibility with { History = true }, false);
        _detailEndAnchor = id;
        _anchorId = id;
        _pinnedHistoryAnchor = null;
        _expandedHistoryCard = id;
        _historyPresentation.Expand(id);
        _historyProtectionDirty = true;
        Arrange();
        if (_liveHistory.TryGetValue(id, out var card) && _historyStack.Offers(card.Card))
            card.Body.ScrollToHome();
    }

    private int DetailEndIndex() => !BookmarkViewOpen && _openedThread is not null && _detailEndAnchor is { } end
        ? Array.FindIndex(_history, row => row.Id == end && row.ThreadId == _openedThread) : -1;

    private void ArrangeHistoryAtRecentRange(bool showHistory)
    {
        _detailEndAnchor = null;
        _pinnedHistoryAnchor = null;
        _expandedHistoryCard = null;
        _openAtProtectedRange = true;
        try
        {
            if (showHistory && !HistoryOpen)
                SetConversation(_visibility with { History = true }, false);
            else Arrange();
        }
        finally { _openAtProtectedRange = false; }
    }

    internal void ShowAcceptedMessage(string id, SendPresentation? presentation)
    {
        if (_closing || _lastPresentedAcceptance == id || !_historyById.TryGetValue(id, out var message))
            return;
        _lastPresentedAcceptance = id;
        if (!ConversationOpen || _composing || presentation != CaptureSendPresentation() ||
            message.OriginalThread is { } original && original.Membership != message.Thread)
            return;
        if (BookmarkViewOpen) RestoreBookmarkReturn();
        if ((_openedThread is not null || !_chronological) && message.Thread is { } membership &&
            _openedThread != membership.ThreadId)
            EnterThread(membership.ThreadId, "thread:" + membership.ThreadId);
        _anchorId = _history.LastOrDefault()?.Id;
        _historyProtectionDirty = true;
        ArrangeHistoryAtRecentRange(showHistory: true);
        VisibilityChanged?.Invoke();
    }

    private void CloseThread()
    {
        using var observation = BeginUserPresentationChange();
        if (_composing) return;
        if (BookmarkViewOpen) { ReturnFromBookmarks(); return; }
        if (_openedThread is null) return;
        ProjectThreadList();
        Arrange();
        VisibilityChanged?.Invoke();
    }

    private void ProjectThreadList()
    {
        _openedThread = null;
        _detailEndAnchor = null;
        RecordConversationInput(restart: true);
        _chronological = false;
        _anchorId = _returnAnchor;
        ResetEmptyReplyOnThreadList();
        ProjectHistory();
    }

    private void ResetEmptyReplyOnThreadList()
    {
        if (MessageInput.IsReadOnly) return;
        _drafts.ReleaseEmptyReply(_draftAttachmentNames.Length != 0);
        RefreshDraftSurface();
    }

    private void ToggleHistoryMode()
    {
        using var observation = BeginUserPresentationChange();
        if (_composing || !HistoryOpen) return;
        if (BookmarkViewOpen) { ReturnFromBookmarks(); return; }
        if (_openedThread is not null)
        {
            CloseThread();
            return;
        }
        RecordConversationInput(restart: true);
        _chronological = !_chronological;
        if (!_chronological) ResetEmptyReplyOnThreadList();
        ProjectHistory();
        Arrange();
        VisibilityChanged?.Invoke();
    }

    public void SelectLatest()
    {
        RecordConversationInput(restart: true);
        SetLatestAnchor();
        RequestArrange();
    }

    private void SetLatestAnchor()
    {
        _detailEndAnchor = null;
        _pinnedHistoryAnchor = null;
        _expandedHistoryCard = null;
        _anchorId = _history.LastOrDefault()?.Id;
    }

    public void SetDraftText(string text)
    {
        _drafts.Write(text);
        RefreshDraftSurface();
    }

    internal void RestoreDraft(ThreadDestination destination, string text)
    {
        _drafts.Restore(destination, text, select: _openedThread is null);
        RefreshDraftSurface();
    }

    internal void ClearAcceptedDraft(ThreadDestination destination, string sentText)
    {
        if (_drafts.ClearAccepted(destination, sentText))
            RefreshDraftSurface();
    }

    private string? ComposerThreadLabelTarget => _drafts.LabelTarget ?? _openedThread;

    private void RefreshThreadChrome()
    {
        var id = ComposerThreadLabelTarget;
        var title = CloudThread(id) is { } cloudTitle ? CloudConversationLabels.Title(cloudTitle)
            : _history.FirstOrDefault(r => r.ThreadId == id && r.Title is not null)?.Title;
        if (title is null && id is not null)
            title = _knownCloudDestinations.ContainsKey(id) && CloudThread(id) is null
                ? "外部会話（接続未確認）" : _knownThreadTitles.GetValueOrDefault(id) ?? "スレッド";
        var label = title ?? "";
        if (_composerTitleText.Text != label) _composerTitleText.Text = label;
        _composerTitleText.ToolTip = CloudThread(id) is { Metadata.Title: null } unknownTitle
            ? label + "\nID：" + unknownTitle.Metadata.Identity.ConversationId : label;
        var replying = _drafts.Target is not null && _drafts.ReplyEnabled;
        var inDetail = _openedThread is not null;
        var cloud = CloudThread(id);
        if (cloud is not null)
        {
            _composerCloudMetadata.Text = CloudConversationLabels.Subtitle(cloud);
            if (_cloudUnreadOutsideRange.FirstOrDefault(item => item.ThreadId == id) is { } hidden)
                _composerCloudMetadata.Text += $"　取得範囲外の新着 {hidden.Count} 件";
            _composerCloudMetadata.ToolTip = _composerCloudMetadata.Text;
            _composerCloudMetadata.Visibility = Visibility.Visible;
            _knownThreadTitles[id!] = CloudConversationLabels.Title(cloud);
        }
        else
        {
            _composerCloudMetadata.Visibility = Visibility.Collapsed;
            _composerCloudMetadata.Text = "";
        }
        var canOpen = ContainsThread(id);
        _composerTitle.IsHitTestVisible = inDetail || canOpen;
        _composerTitle.Cursor = inDetail || canOpen ? Cursors.Hand : Cursors.Arrow;
        DescribeButton(_composerTitle, inDetail ? "スレッド一覧に戻る" : canOpen ? label + "を開く" : "新規");
        _composerTitle.Background = replying ? Gold : ActionPaper;
        _composerTitleText.Opacity = replying ? 1 : 0.60;
        _composerLeadingAction.Content = inDetail ? "‹" : "↪";
        _composerLeadingAction.IsEnabled = inDetail || _drafts.ReplyEnabled || _drafts.LabelTarget is not null;
        _composerLeadingAction.Background = !inDetail && replying ? Gold : ActionPaper;
        DescribeButton(_composerLeadingAction, inDetail ? "スレッド一覧に戻る" :
            replying ? "返信先を解除して新規にする" : "返信先に設定");
    }

    private void RefreshDraftSurface()
    {
        RefreshThreadChrome();
        var destinationChanged = _displayedDraftDestination != _drafts.Destination;
        _displayedDraftDestination = _drafts.Destination;
        if (string.Equals(_draft, _drafts.Text, StringComparison.Ordinal))
        {
            if (destinationChanged)
                DraftChanged?.Invoke();
            return;
        }
        _draft = _drafts.Text;
        var text = _draft;
        _assigningDraft = true;
        try
        {
            MessageInput.Text = text;
            MessageInput.CaretIndex = 0;
            MessageInput.ScrollToHome();
        }
        finally { _assigningDraft = false; }
        RequestArrange();
        DraftChanged?.Invoke();
    }

    public void SetComposing(bool composing)
    {
        if (_composing == composing) return;
        if (composing)
        {
            _conversationIntent++;
            _historyCardClicks.Cancel();
            foreach (var summary in _threadCards.Values)
                if (summary.Element is Border { Child: ThreadSummaryButton button }) button.CancelPointer();
        }
        _composing = composing;
        ComposerIdleProtectionChanged();
        if (!composing) RequestArrange();
    }

    private void EditorChanged(object sender, TextChangedEventArgs e)
    {
        if (_assigningDraft) return;
        RecordConversationInput();
        _draft = MessageInput.Text;
        _drafts.Write(_draft);
        RefreshDraftSurface();
        RequestArrange();
        DraftChanged?.Invoke();
    }

    internal event Action<int>? DraftAttachmentRemovalRequested;

    internal void SetDraftAttachmentNames(IReadOnlyList<string> names, bool canRemove)
    {
        if (!_draftAttachmentNames.SequenceEqual(names))
        {
            _draftAttachmentNames = names.ToArray();
            _draftAttachmentRows.Children.Clear();
            for (var i = 0; i < names.Count; i++)
            {
                var index = i;
                var name = names[i];
                var row = new DockPanel { Height = DraftAttachmentRowHeight };
                var remove = SymbolButton("×", name + "を添付から外す");
                remove.Width = 26;
                remove.Focusable = true;
                remove.Click += (_, args) =>
                {
                    args.Handled = true;
                    if (remove.IsEnabled)
                        DraftAttachmentRemovalRequested?.Invoke(index);
                };
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
                var label = Label(name, 12);
                label.VerticalAlignment = VerticalAlignment.Center;
                label.Padding = new Thickness(4, 0, 4, 0);
                label.TextWrapping = TextWrapping.NoWrap;
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.ToolTip = name;
                row.Children.Add(label);
                _draftAttachmentRows.Children.Add(row);
            }
            _draftAttachmentList.Visibility = names.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            _draftAttachmentList.ScrollToTop();
        }
        _draftAttachmentList.IsEnabled = canRemove;
    }

    private void MoveDraft(int direction)
    {
        if (_composing) return;
        MessageInput.Focus();
        // Let the active native editor own page/caret navigation. Do not
        // rebuild private line layout from a viewport-offset or line index.
        var command = direction < 0 ? EditingCommands.MoveUpByPage : EditingCommands.MoveDownByPage;
        if (command.CanExecute(null, MessageInput))
            command.Execute(null, MessageInput);
        else if (direction < 0)
            MessageInput.PageUp();
        else
            MessageInput.PageDown();
    }

    private int AnchorPosition()
    {
        var index = Array.FindIndex(_history, item => item.Id == _anchorId);
        var normal = index >= 0 ? index : _history.Length - 1;
        return _historyIdle.Stage == HistoryIdleStage.Hidden ? Math.Max(normal, _historyProtectedStart) : normal;
    }

    private readonly record struct HistoryViewport(int First, int Last, int Count)
    {
        public bool HasRows => Count > 0;
    }

    // Only the committed stack slots are navigation inputs. The original
    // detail target and candidate slice can differ from the actual viewport.
    private HistoryViewport CaptureHistoryViewport()
    {
        if (!_historyStack.IsMeasureValid || !_historyStack.IsArrangeValid)
            return default;
        var first = -1;
        var last = -1;
        var count = 0;
        for (var i = 0; i < _historyStack.Children.Count; i++)
        {
            if (!_historyStack.Offers(_historyStack.Children[i])) continue;
            var position = _renderedHistoryStart + i;
            if (i >= _renderedRows.Length || position < 0 || position >= _history.Length ||
                _history[position].Id != _renderedRows[i].Id ||
                (count > 0 && position != last + 1))
                return default; // layout/projection no longer agree
            if (count == 0) first = position;
            last = position;
            count++;
        }
        return new(first, last, count);
    }

    private int HistoryNavigationOrigin(HistoryViewport viewport)
    {
        if (viewport.HasRows) return viewport.First;
        // Hidden history has an explicit virtual end for restoration. It is
        // not an offered card or a reason to close a visible history window.
        return _historyIdle.Stage == HistoryIdleStage.Hidden && AnchorPosition() == _history.Length
            ? _history.Length : -1;
    }

    private HistoryCard? SoleScrollableHistoryCard() => SoleScrollableHistoryCard(CaptureHistoryViewport());

    private HistoryCard? SoleScrollableHistoryCard(HistoryViewport viewport)
    {
        if (viewport.Count != 1 || viewport.First != viewport.Last) return null;
        var id = _history[viewport.First].Id;
        return _liveHistory.TryGetValue(id, out var card) && !card.Collapsed ? card : null;
    }

    private void ScrollHistoryWheel(int delta)
    {
        if (_composing || !HistoryOpen || delta == 0) return;
        RecordConversationInput();
        if (_historyMaximum <= 0) return;
        if (SoleScrollableHistoryCard() is { } card && ScrollBody(card.Body, delta))
        {
            _wheelRemainder = 0;
            return;
        }
        _wheelRemainder += delta;
        while (Math.Abs(_wheelRemainder) >= 120)
        {
            var sign = Math.Sign(_wheelRemainder);
            _wheelRemainder -= sign * 120;
            NavigateHistory(sign > 0 ? -1 : 1, recordInput: false);
            if (Math.Abs(_wheelRemainder) >= 120) Conversation.UpdateLayout();
        }
    }

    private void MoveHistory(int direction) => NavigateHistory(direction, recordInput: true);

    private void NavigateHistory(int direction, bool recordInput, ScrollGestureInput? motionInput = null)
    {
        ConfirmHistoryCardMovement();
        if (motionInput is null) ResetHistoryMovementEvidence();
        if (_composing || _history.Length == 0 || !HistoryOpen || _historyMaximum <= 0) return;
        var viewport = CaptureHistoryViewport();
        var current = HistoryNavigationOrigin(viewport);
        if (current < 0) return;
        if (recordInput) RecordConversationInput();
        if (SoleScrollableHistoryCard(viewport) is { } entry &&
            (motionInput is { } input ? ScrollObservedHistoryBody(entry, -direction * 120, input) :
                ScrollBody(entry.Body, -direction * 120))) return;
        var target = current + direction;
        if (target < 0)
        {
            RequestCloudHistory(_openedThread, older: true, userInitiated: true);
            return;
        }
        if (target >= _history.Length) return;
        var before = VisibleHistoryPages();
        var observeCard = motionInput is { } && MotionViewportIsReal(viewport);
        _historyIdle.Restart();
        var selected = _anchorId = _history[target].Id;
        if (observeCard && motionInput is { } physical)
            BeginHistoryCardMovement(physical, current, target, selected);
        _expandedHistoryCard = null;
        // The clicked-end anchor only determines the initial presentation.
        // Every subsequent card move starts at the actual displayed leading row.
        _detailEndAnchor = null;
        _pinnedHistoryAnchor = selected;
        _historyProtectionDirty = true;
        Arrange();
        ConfirmHistoryCardMovement();
        Conversation.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            ConfirmHistoryCardMovement();
            if (_closing || !HistoryOpen || (_detailEndAnchor ?? _anchorId) != selected ||
                !_liveHistory.TryGetValue(selected, out var card) || !_historyStack.Offers(card.Card)) return;
            if (direction < 0 && !card.Collapsed) card.Body.ScrollToEnd();
            else card.Body.ScrollToHome();
            UpdateHistoryScrollBar();
        }));
        QueueHistoryRead(HistoryReadGesture.Navigation, before, ignoreComposerFocus: true);
        VisibilityChanged?.Invoke();
    }

    private void UpdateHistoryScrollBar()
    {
        if (_closing || _updatingHistoryScrollBar || _historyScrollBar.IsMouseCaptureWithin) return;
        // One accepted native viewport, not the history archive or the
        // unoffered candidate rows. NativeHistoryStack only fits whole cards
        // after its first slot; card-to-card navigation changes the view.
        if (_arranging || _arrangeQueued || !_historyStack.IsArrangeValid || !_historyStack.IsMeasureValid) return;
        var card = HistoryOpen && Conversation.IsVisible ? SoleScrollableHistoryCard() : null;
        var body = card?.Body;
        var position = body is not null
            ? HistoryScrollPosition.From(body.IsVisible && body.IsMeasureValid && body.IsArrangeValid && body.ActualHeight > 0,
                body.ExtentHeight, body.ViewportHeight, body.VerticalOffset) : default;
        _updatingHistoryScrollBar = true;
        try
        {
            _historyScrollBarCard = position.Visible ? card : null;
            _historyScrollBarBody = position.Visible ? body : null;
            _historyScrollBar.Visibility = position.Visible ? Visibility.Visible : Visibility.Hidden;
            if (!position.Visible) return;
            _historyScrollBar.Maximum = position.Maximum;
            _historyScrollBar.ViewportSize = position.Viewport;
            _historyScrollBar.LargeChange = position.Viewport;
            _historyScrollBar.Value = position.Value;
            var external = CloudThread(_openedThread) is not null && !BookmarkViewOpen;
            var state = _cloudStates.FirstOrDefault(s => s.ThreadId == _openedThread);
            var pending = external && (_cloudPageRequests.Any(r => r.ThreadId == _openedThread) || state is { Loading: true } or { CatalogPending: true });
            var unknownRange = external && (state is not { HasMoreOlder: false, VerifiedRange: true, HistoryMayHaveGaps: false } || pending);
            var canContinue = external && CanRequestOlderCloudPage;
            var description = unknownRange
                ? pending ? "現在の履歴本文の位置（過去履歴の取得待ち・全長未確定）"
                    : canContinue ? "現在の履歴本文の位置（過去履歴の取得可能・全長未確定）"
                    : "現在の履歴本文の位置（続行先未確認・全長未確定）"
                : "現在の履歴本文の位置（別カードへは履歴移動）";
            _historyScrollBar.Tag = unknownRange
                ? pending ? "PendingOlder" : canContinue ? "MoreOlder" : "UnknownOlder" : null;
            _historyScrollBar.ToolTip = description;
            System.Windows.Automation.AutomationProperties.SetName(_historyScrollBar, description);
        }
        finally { _updatingHistoryScrollBar = false; }
    }

    private void SeekHistoryScrollBar(double position)
    {
        if (_closing || !HistoryOpen || !_historyScrollBar.IsVisible || _composing ||
            _composerDragActive || _historyStack.IsMouseCaptureWithin || _composerBody.IsMouseCaptureWithin ||
            DesktopShortcutBlocked?.Invoke() == true) return;
        // The range was published for this exact offered card. A receipt,
        // disclosure or other view change while the thumb is captured must
        // not route its old value into a different card/body.
        var card = _historyScrollBarCard;
        if (card is null || !ReferenceEquals(card, SoleScrollableHistoryCard())) return;
        var body = card.Body;
        if (!ReferenceEquals(body, _historyScrollBarBody)) return;
        var current = HistoryScrollPosition.From(body.IsVisible,
            body.ExtentHeight, body.ViewportHeight, body.VerticalOffset);
        if (!current.Visible) return;
        _historyCardClicks.Cancel();
        // ValueChanged can also be raised by code/automation. Only an actual
        // user-held scrollbar route can produce local navigation evidence.
        var manual = _historyScrollBar.IsMouseCaptureWithin &&
            (_historyThumbDragActive || System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed);
        ResetWheelJourneyCore(preserveHistoryEvidence: manual);
        RecordConversationInput();
        var requested = Math.Clamp(position, 0, current.Maximum);
        if (manual)
        {
            PanelWheelInput?.Invoke(true);
            SeekObservedHistoryBody(card, requested, new(Environment.TickCount64, null, HistoryInputKind.ScrollBar));
        }
        else body.ScrollToVerticalOffset(requested);
    }

    private HistoryPageIdentity HistoryPage(string key) =>
        new(key, 0, 0, _renderedRows.FirstOrDefault(row => row.Id == key && row.ShowsThreadTitle &&
            !row.IsStandaloneThreadCard)?.ThreadId);

    private HistoryPageIdentity[] VisibleHistoryPages() =>
        _renderedKeys.Where(key => _liveHistory.TryGetValue(key, out var card) && IsLaidOutHistoryCard(card.Card))
            .Select(HistoryPage).ToArray();

    private void UpdateHistoryComposerShortcut()
    {
        var available = HistoryOpen && !ComposerOpen;
        HistoryComposerButton.IsEnabled = available;
        HistoryComposerButton.Opacity = available ? 1 : 0.45;
        HistoryComposerButton.ToolTip = available ? "話しかける" : ComposerOpen ? "入力窓は開いています" : "履歴を開くと使えます";
    }

    private void UpdateHistoryArrows()
    {
        _older.IsEnabled = InspectVertical(-1) != VerticalStep.None;
        _newer.IsEnabled = InspectVertical(1) != VerticalStep.None;
    }

    private bool IsOfferedHistoryRow(string id) =>
        (_liveHistory.TryGetValue(id, out var message) && _historyStack.Offers(message.Card)) ||
        (_threadCards.TryGetValue(id, out var summary) && _historyStack.Offers(summary.Element));

    private void QueueHistoryRead(HistoryReadGesture gesture, HistoryPageIdentity[] before, bool ignoreComposerFocus)
    {
        if (_closing || BookmarkViewOpen || _historyReadMaskedByRetreat || !Conversation.IsVisible || !HistoryOpen)
            return;
        // Remember only pages offered by this gesture. A pending receive/layout
        // cannot expand the set before WPF commits the arrange.
        var openThreadId = _openedThread;
        var detailEnd = _detailEndAnchor;
        var offered = _renderedKeys.Select(HistoryPage).ToArray();
        if (offered.Length == 0 || (gesture == HistoryReadGesture.Navigation && before.SequenceEqual(offered)))
            return;
        Conversation.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_closing || BookmarkViewOpen || _historyReadMaskedByRetreat ||
                !Conversation.IsVisible || !HistoryOpen || _openedThread != openThreadId ||
                detailEnd is not null && detailEnd != _detailEndAnchor)
                return;
            var composerFocused = !ignoreComposerFocus && _composerBody.IsKeyboardFocusWithin;
            var active = Conversation.IsActive;
            var laidOut = VisibleHistoryPages().ToHashSet();
            var targets = HistoryReadPolicy.Targets(gesture, active, composerFocused, before, offered,
                laidOut, _unread, openThreadId);
            if (targets.Length > 0)
                MarkCombinedHistoryRead(targets);
        }));
    }

    private bool IsLaidOutHistoryCard(FrameworkElement card)
    {
        if (!_historyStack.Offers(card) || !card.IsVisible || !card.IsArrangeValid || card.ActualWidth <= 0 || card.ActualHeight <= 0
            || PresentationSource.FromVisual(card) is null)
            return false;
        var origin = card.TranslatePoint(new Point(0, 0), Conversation);
        // An overflowed/clipped card is not evidence of viewing.
        return origin.X >= -1 && origin.X + card.ActualWidth <= Conversation.ActualWidth + 1
            && origin.Y >= -1 && origin.Y + card.ActualHeight <= Conversation.ActualHeight + 1;
    }

    private void LeaveHistoryDisplay()
    {
        _historyCardClicks.Cancel();
        if (BookmarkViewOpen) RestoreBookmarkReturn();
        _detailEndAnchor = null;
        _expandedHistoryCard = null;
        _historyIdleTimer.Stop();
        _historyPresentation.LeftDisplay(_displayedHistory);
        _displayedHistory.Clear();
        if (!_composing && !MessageInput.IsReadOnly)
        {
            _drafts.Observe(null);
            RefreshDraftSurface();
        }
        _historySourceViews.Clear();
        if (_historyImageOverrides.Count > 0) _historyProtectionDirty = true;
        _historyImageOverrides.Clear();
    }

    private string? VisibleThreadCandidate()
    {
        if (!HistoryOpen || BookmarkViewOpen) return null;
        if (_openedThread is not null) return _openedThread;
        // Include summaries for already-read threads, not just cards
        // eligible for message read receipts.
        return _renderedRows.LastOrDefault(IsLaidOutHistoryRow)?.ThreadId;
    }

    private bool IsLaidOutHistoryRow(HistoryRow row)
    {
        var element = row.IsSummary
            ? _threadCards.GetValueOrDefault(row.Id).Element
            : _liveHistory.GetValueOrDefault(row.Id)?.Card;
        return element is not null && IsLaidOutHistoryCard(element);
    }

    private void QueueHistoryDisplayCommit()
    {
        if (_historyDisplayCommitQueued || _closing || !ConversationOpen || !Conversation.IsVisible)
            return;
        _historyDisplayCommitQueued = true;
        Conversation.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _historyDisplayCommitQueued = false;
            if (_closing || !ConversationOpen || !Conversation.IsVisible || _arranging || _arrangeQueued ||
                !_conversationRoot.IsMeasureValid || !_conversationRoot.IsArrangeValid ||
                (HistoryOpen && (!_historyStack.IsMeasureValid || !_historyStack.IsArrangeValid)))
                return;
            UpdateHistoryScrollBar();
            if (!HistoryOpen)
            {
                UpdateComposerIdleDisplay();
                return;
            }
            // The final stack slots own page membership. The stricter screen-
            // geometry test for read receipts can fail during native moves or
            // rounding; that must not undo a user's disclosure choice.
            var next = _renderedKeys.Where(id => _liveHistory.TryGetValue(id, out var card) &&
                _historyStack.Offers(card.Card)).ToHashSet(StringComparer.Ordinal);
            if (!BookmarkViewOpen && !_composing && !MessageInput.IsReadOnly)
            {
                _drafts.Observe(VisibleThreadCandidate());
                RefreshDraftSurface();
            }
            _historyPresentation.LeftDisplay(_displayedHistory.Except(next));
            _displayedHistory = next;
            var sourceChanged = _historySourceViews.RemoveWhere(id => !next.Contains(id)) > 0;
            var imagesChanged = _historyImageOverrides.RemoveWhere(id => !next.Contains(id)) > 0;
            if (imagesChanged) _historyProtectionDirty = true;
            if (sourceChanged || imagesChanged) RequestArrange();
            UpdateComposerIdleDisplay();
            _ = LoadVisibleAttachmentPreviews();
        }));
    }

    private async Task LoadVisibleAttachmentPreviews()
    {
        var load = LoadAttachmentPreviewRequested;
        if (_attachmentPreviewPumpRunning || load is null)
            return;
        _attachmentPreviewPumpRunning = true;
        var restart = false;
        try
        {
            while (!_closing && HistoryOpen && Conversation.IsVisible && !_arranging && !_arrangeQueued &&
                _historyStack.IsMeasureValid && _historyStack.IsArrangeValid)
            {
                var next = _renderedKeys.Where(_liveHistory.ContainsKey)
                    .Select(id => (Id: id, Card: _liveHistory[id]))
                    .Where(entry => entry.Card.AttachmentStrip?.IsVisible == true && IsLaidOutHistoryCard(entry.Card.Card))
                    .SelectMany(entry => entry.Card.AttachmentPreviews.Select(preview => (entry.Id, Preview: preview)))
                    .FirstOrDefault(entry => !entry.Preview.Attempted &&
                        _historyById.TryGetValue(entry.Id, out var source) &&
                        source.Attachments?.Contains(entry.Preview.File) == true);
                if (next.Preview is not { } preview)
                    break;
                preview.Attempted = true;
                preview.Feedback.Text = "画像を読み込み中…";
                bool Current() => !_closing && HistoryOpen && Conversation.IsVisible &&
                    _liveHistory.TryGetValue(next.Id, out var live) &&
                    live.AttachmentPreviews.Any(item => ReferenceEquals(item, preview)) &&
                    live.AttachmentStrip?.IsVisible == true && _historyStack.Offers(live.Card) &&
                    _historyById.TryGetValue(next.Id, out var source) && source.Attachments?.Contains(preview.File) == true;
                var bitmap = await load(next.Id, preview.File, () =>
                {
                    if (Current()) preview.Feedback.Text = "画像を表示できません";
                });
                if (!Current())
                {
                    // Re-offering the same retained card may retry; obsolete
                    // completions never paint or invalidate the current view.
                    preview.Attempted = false;
                    restart = true;
                    break;
                }
                preview.Image.Source = bitmap;
                preview.Image.Visibility = bitmap is null ? Visibility.Collapsed : Visibility.Visible;
                preview.Feedback.Text = bitmap is null ? "画像を表示できません" : "";
                preview.Feedback.Visibility = bitmap is null ? Visibility.Visible : Visibility.Collapsed;
                // Updating the image can invalidate layout; wait for the
                // next display commit before selecting another visible slot.
                if (!_closing && HistoryOpen && Conversation.IsVisible)
                    RequestArrange();
            }
        }
        finally
        {
            _attachmentPreviewPumpRunning = false;
            // Yield back to the same committed-display path used on arrange
            // and LayoutUpdated. If a new layout is pending, its completion
            // will offer the visible slots again instead of losing a request
            // to an independent pump invocation during invalid geometry.
            if (restart)
                QueueHistoryDisplayCommit();
        }
    }

    private static bool CanPreviewAttachment(MessageAttachment attachment) =>
        AttachmentPreviewPolicy.IsCandidate(attachment.Name, attachment.Length);

    private static double AttachmentRowsHeight(ChatMessage message) =>
        (message.Attachments?.Count ?? 0) * HistoryAttachmentRowHeight;

    private static double AttachmentStripHeight(ChatMessage message, double budget, double chrome)
    {
        // One bounded strip shares the height of a card regardless of the
        // number or aspect ratio of its images. Always leave room for text.
        if (message.Attachments?.Any(CanPreviewAttachment) != true)
            return 0;
        var height = Math.Min(HistoryAttachmentPreviewHeight, budget - chrome - AttachmentRowsHeight(message) - 44);
        return height >= 32 ? Math.Floor(height) : 0;
    }

    private HistoryBodyMeasurement MeasureHistoryCard(ChatMessage message, double width, DpiScale dpi, double strip)
    {
        var text = MeasureHistory(message, width, dpi);
        var rows = AttachmentRowsHeight(message);
        if (rows == 0)
            return text;
        var excerpts = text.Excerpts.Select(excerpt => excerpt with { Height = excerpt.Height + rows }).ToArray();
        if (!text.CanCollapse && strip > 0)
            excerpts = [new(message.Text, text.FullHeight + rows)];
        return new(text.FullHeight + rows + strip, excerpts);
    }

    private static double AvailableImageHeight(double strip, double budget, double chrome, HistoryExcerpt? excerpt)
    {
        // Do not replace or shorten the displayed body when only images are toggled.
        var height = excerpt is null ? strip : Math.Min(strip, Math.Floor(budget - chrome - excerpt.Height));
        return height >= 32 ? height : 0;
    }

    private double VisibleImageHeight(string id, double availableHeight, bool collapsed)
    {
        var showImages = _historyImageOverrides.Contains(id) ? collapsed : !collapsed;
        return showImages ? availableHeight : 0;
    }

    private static void RenderHistoryAttachmentStrip(HistoryCard card, double width, double availableHeight, double shownHeight)
    {
        if (card.AttachmentStrip is not { } panel || card.AttachmentDisclosure is not { } button)
            return;
        panel.MaxWidth = width;
        panel.Height = shownHeight;
        panel.Visibility = shownHeight > 0 ? Visibility.Visible : Visibility.Collapsed;
        button.Visibility = availableHeight > 0 ? Visibility.Visible : Visibility.Collapsed;
        button.Opacity = shownHeight > 0 ? 1 : .65;
        DescribeButton(button, shownHeight > 0 ? "画像だけ閉じる" : "画像だけ展開する");
    }

    private void ToggleHistoryImages(string id)
    {
        using var observation = BeginUserPresentationChange();
        if (!_liveHistory.TryGetValue(id, out var card) || card.AttachmentDisclosure?.Visibility != Visibility.Visible ||
            !_historyStack.Offers(card.Card)) return;
        if (!_historyImageOverrides.Remove(id)) _historyImageOverrides.Add(id);
        _historyProtectionDirty = true;
        RequestArrange();
    }

    private static double HistoryCardMinimum(ChatMessage message, double chrome, HistoryExcerpt? excerpt, double visibleImages) =>
        excerpt is not null ? chrome + excerpt.Height + visibleImages :
        visibleImages > 0 ? chrome + AttachmentRowsHeight(message) + visibleImages + 44 : 0;

    private HistoryBodyMeasurement MeasureHistory(ChatMessage message, double width, DpiScale dpi)
    {
        var key = (width, dpi.DpiScaleX, dpi.DpiScaleY, _historyPreviewLines);
        if (_measurementKey != key)
        {
            _measurementKey = key;
            _historyMeasurements.Clear();
        }
        if (_historyMeasurements.TryGetValue(message.Id, out var cached) && cached.Text == message.Text)
            return cached.Measurement;
        if (_historyMeasurements.Count >= 256) _historyMeasurements.Clear();
        var measurement = HistoryBodyMeasurement.Measure(HistoryBodyBox(), message.Text, width, dpi, _historyPreviewLines);
        _historyMeasurements[message.Id] = (message.Text, measurement);
        return measurement;
    }

    private void SetHistoryCollapsed(string id, bool collapsed)
    {
        using var observation = BeginUserPresentationChange();
        if (!_liveHistory.TryGetValue(id, out var card) || card.Disclosure.Visibility != Visibility.Visible ||
            !_historyStack.Offers(card.Card) || card.Collapsed == collapsed) return;
        _historyImageOverrides.Remove(id);
        if (collapsed)
        {
            if (_expandedHistoryCard == id) _expandedHistoryCard = null;
            _historyPresentation.Collapse(id);
        }
        else
        {
            // Explicitly opening another long card changes the reading
            // location, so resume the ordinary expansion policy.
            if (_detailEndAnchor is { } end && end != id) _detailEndAnchor = null;
            _historyPresentation.Expand(id);
            _expandedHistoryCard = id;
            RecordConversationInput();
            // A disclosure can be operated only on an offered card. Mark it
            // even if the next stable display commit has not run yet.
            _displayedHistory.Add(id);
        }
        _historyProtectionDirty = true;
        RequestArrange();
    }

    private void ClearHistory()
    {
        _lastConversationPlan = null;
        _historyStack.Children.Clear();
        _historyStack.SetPreviewMinimums([]);
        _renderedKeys.Clear();
        _liveHistory.Clear();
        _threadCards.Clear();
        _renderedRows = [];
    }

    private int ChooseUnreadAnchor(UnreadPlacement request, int oldest, int count, double bodyWidth,
        double available, double minimum, double chrome, OverlaySide side, double scale, DpiScale dpi, HistoryPresentation policy)
    {
        if (available < minimum) return oldest;
        var previous = Array.FindIndex(_history, item => item.Id == request.VisibleAnchor);
        if (previous < 0 || previous >= oldest || oldest - previous >= count) return oldest;

        var width = bodyWidth + 2 * (BubbleLayout.RoundUp(BubbleLayout.TailDepth, scale) +
            BubbleLayout.RoundUp(BubbleLayout.FramePadding, scale) + BubbleLayout.RoundUp(BubbleLayout.FrameBorder, scale));
        var probes = new Dictionary<string, (HistoryCard Card, double Minimum)>();
        int NewestVisibleUnread(int start)
        {
            var room = available;
            var newest = -1;
            for (var i = start; i < Math.Min(start + count, _history.Length); i++)
            {
                if (room < minimum) break;
                var row = _history[i];
                if (row.Message is not { } message)
                {
                    var summary = BuildThreadCard(row);
                    summary.UseLayoutRounding = true;
                    VisualTreeHelper.SetRootDpi(summary, dpi);
                    summary.Measure(new Size(width, room));
                    room -= Math.Min(room, summary.DesiredSize.Height);
                    continue;
                }
                if (!probes.TryGetValue(message.Id, out var probe))
                {
                    var card = BuildHistoryCard(message, bodyWidth, side, row, probe: true);
                    var rowChrome = row.CloudThread is null ? chrome : BubbleLayout.CloudHistoryChrome(side, Gap, scale);
                    var strip = AttachmentStripHeight(message, available, rowChrome);
                    var measure = MeasureHistoryCard(message, bodyWidth, dpi, strip);
                    var excerpt = measure.CanCollapse && policy.IsCollapsed(message.Id)
                        ? measure.Excerpts.LastOrDefault(x => x.Height + rowChrome <= available)
                        : null;
                    RenderHistoryBody(card, excerpt, bodyWidth, _historySourceViews.Contains(message.Id));
                    var imageSpace = AvailableImageHeight(strip, available, rowChrome, excerpt);
                    var visibleImages = VisibleImageHeight(message.Id, imageSpace, excerpt is not null);
                    RenderHistoryAttachmentStrip(card, bodyWidth, imageSpace, visibleImages);
                    probe = (card, Math.Max(rowChrome + 44, HistoryCardMinimum(message, rowChrome, excerpt, visibleImages)));
                    probes.Add(message.Id, probe);
                }
                if (room < probe.Minimum) break;
                probe.Card.Card.UseLayoutRounding = true;
                VisualTreeHelper.SetRootDpi(probe.Card.Card, dpi);
                probe.Card.Card.Measure(new Size(width, room));
                var height = Math.Min(room, probe.Card.Card.DesiredSize.Height);
                if (height <= 0) break;
                if (i == oldest || request.Unread.Contains(message.Id)) newest = i;
                room -= height;
            }
            return newest;
        }

        // Starting at the oldest unread gives maximum space to the unread
        // range. Keep earlier cards only when the same unread range still fits.
        var best = NewestVisibleUnread(oldest);
        for (var start = previous; start < oldest; start++)
        {
            var newest = NewestVisibleUnread(start);
            if (newest >= oldest && newest >= best) return start;
        }
        return oldest;
    }

    private sealed record HistoryCardPlan(HistoryRow Row, HistoryExcerpt? Preview,
        double ImageSpace, double Images, double Minimum, bool CanCollapse, bool HasImages,
        bool ShowSource, bool Unread, bool Marked, bool Back, bool Dimmed);
    private sealed record HistoryPlan(double Width, double Available, OverlaySide Side, double Scale,
        DpiScale Dpi, double Minimum, string? Anchor, int First, int ExpandedIndex, bool PinFirst, bool Hint,
        HistoryPresentation.LayoutSnapshot Policy, bool ProtectionRecalculated,
        double LayoutAvailable, HistoryCardPlan[] Rows, int LocalYear);

    private HistoryPlan PlanHistory(double bodyWidth, double available, OverlaySide side, double scale,
        DpiScale dpi, double composerHeight)
    {
        var minimum = BubbleLayout.HistoryChrome(side, Gap, scale) + 44;
        var policy = new HistoryPresentation();
        policy.RestoreLayout(_historyPresentation.CaptureLayout());
        var anchor = _anchorId;
        var key = (bodyWidth, dpi.DpiScaleX, dpi.DpiScaleY, _historyPreviewLines);
        var localYear = DateTime.Now.Year;
        HistoryPlan Empty(bool hint) => new(bodyWidth, 0, side, scale, dpi, minimum, anchor, 0, -1, false,
            hint, policy.CaptureLayout(), false, 0, [], localYear);
        if (!HistoryOpen || _history.Length == 0 || bodyWidth < BubbleLayout.MinimumBodyWidth || available < minimum)
            return Empty(HistoryOpen && (_history.Length != 0 || BookmarkViewOpen || OpenedCloudNotice() is not null));
        var chrome = BubbleLayout.HistoryChrome(side, Gap, scale);
        var layoutAvailable = Math.Max(0, available - composerHeight);
        var recalculate = _historyProtectionDirty || _protectionBudget != (layoutAvailable, side) ||
            _protectionMeasurementKey != key;
        if (recalculate)
        {
            policy.Recalculate(_history.Reverse().Select(message => message.Id), (id, usePreview) =>
            {
                if (!_historyById.TryGetValue(id, out var original)) return minimum;
                var rowChrome = _knownCloudDestinations.ContainsKey(original.Thread?.ThreadId ?? "")
                    ? BubbleLayout.CloudHistoryChrome(side, Gap, scale) : chrome;
                var strip = AttachmentStripHeight(original, layoutAvailable, rowChrome);
                var measure = MeasureHistoryCard(original, bodyWidth, dpi, strip);
                var excerpt = usePreview && measure.CanCollapse ? measure.Preview : null;
                var imageSpace = AvailableImageHeight(strip, layoutAvailable, rowChrome, excerpt);
                return rowChrome + (excerpt?.Height ?? measure.FullHeight - strip)
                    + VisibleImageHeight(id, imageSpace, excerpt is not null);
            }, layoutAvailable, _displayedHistory, minimum);
        }

        // Choose the initial slice from the same policy that protects recent
        // cards. Explicit message navigation and subsequent refresh retain
        // their own anchor instead of jumping to this range.
        if (_openAtProtectedRange && policy.OldestProtectedId is { } recent)
            anchor = recent;

        var count = Math.Max(1, (int)(available / minimum));
        // Only an explicit unread gesture may backfill before its first unread.
        // Ordinary latest/received cards still use the usual forward slice.
        var found = Array.FindIndex(_history, row => row.Id == anchor);
        var normal = found >= 0 ? found : _history.Length - 1;
        var first = _historyIdle.Stage == HistoryIdleStage.Hidden ? Math.Max(normal, _historyProtectedStart) : normal;
        var end = DetailEndIndex();
        if (end >= 0)
        {
            // Candidate range ends at the clicked row. NativeHistoryStack
            // lays out from the bottom, trimming only earlier overflow.
            first = Math.Max(0, end - count + 1);
            if (_historyIdle.Stage == HistoryIdleStage.Hidden) first = Math.Max(first, _historyProtectedStart);
            if (first > end) return Empty(false) with { Available = available };
            count = end - first + 1;
            anchor = _history[first].Id;
        }
        if (first == _history.Length) return Empty(false) with { Available = available };
        if (end < 0 && _unreadPlacement is { } request && _history[first].Id == request.OldestId)
        {
            first = ChooseUnreadAnchor(request, first, count, bodyWidth, layoutAvailable, minimum, chrome, side, scale, dpi, policy);
            anchor = _history[first].Id;
        }
        var openIndex = _expandedHistoryCard is { } openId ? Array.FindIndex(_history, row => row.Id == openId) : -1;
        var expandedIndex = -1;
        if (openIndex >= 0 && (end < 0 || openIndex == end) &&
            (_historyIdle.Stage != HistoryIdleStage.Hidden || openIndex >= _historyProtectedStart))
        {
            // When the screen shrinks, keep the target inside the bounded
            // candidate range instead of dropping the manual disclosure.
            if (end < 0) first = Math.Clamp(first, Math.Max(0, openIndex - count + 1), openIndex);
            expandedIndex = openIndex - first;
        }
        var pin = end < 0 && (_unreadPlacement is not null || _pinnedHistoryAnchor == _history[first].Id);
        var rows = _history.Skip(first).Take(count).Select((row, i) =>
        {
            var id = row.Id;
            var dimmed = _historyIdle.RowStage(first + i, _historyProtectedStart) == HistoryIdleStage.Dimmed;
            if (row.Message is not { } message)
                return new HistoryCardPlan(row, null, 0, 0, 0, false, false, false, false, false, false, dimmed);
            var rowChrome = row.CloudThread is null ? chrome : BubbleLayout.CloudHistoryChrome(side, Gap, scale);
            var strip = AttachmentStripHeight(message, layoutAvailable, rowChrome);
            var measure = MeasureHistoryCard(message, bodyWidth, dpi, strip);
            var preview = measure.CanCollapse && policy.IsCollapsed(id)
                ? measure.Excerpts.LastOrDefault(excerpt => excerpt.Height + rowChrome <= layoutAvailable) : null;
            var imageSpace = AvailableImageHeight(strip, layoutAvailable, rowChrome, preview);
            var images = VisibleImageHeight(id, imageSpace, preview is not null);
            var cardMinimum = HistoryCardMinimum(message, rowChrome, preview, images);
            if (row.CloudThread is not null) cardMinimum = Math.Max(cardMinimum, rowChrome + 44);
            return new HistoryCardPlan(row, preview, imageSpace, images, cardMinimum, measure.CanCollapse,
                strip > 0, _historySourceViews.Contains(id), IsHistoryUnread(id) && row.Bookmarkable,
                _bookmarks.Contains(id), _openedThread is not null || BookmarkViewOpen, dimmed);
        }).ToArray();
        return new(bodyWidth, available, side, scale, dpi, minimum, anchor, first, expandedIndex, pin, true,
            policy.CaptureLayout(), recalculate, layoutAvailable, rows, localYear);
    }

    private void ConfigureHistoryCard(HistoryCard card, HistoryCardPlan plan, double width, OverlaySide side)
    {
        var row = plan.Row;
        var message = row.Message!;
        PresentationOpacity.SetDimmed(card.Card, plan.Dimmed, IdleSurfaceOpacity);
        ApplyHistoryHeader(card, row, message);
        card.Collapsed = plan.Preview is not null;
        RenderHistoryBody(card, plan.Preview, width, plan.ShowSource);
        RenderHistoryAttachmentStrip(card, width, plan.ImageSpace, plan.Images);
        card.Disclosure.Visibility = plan.CanCollapse ? Visibility.Visible : Visibility.Collapsed;
        card.Disclosure.Content = DisclosureStateGlyph(!card.Collapsed);
        DescribeButton(card.Disclosure, plan.HasImages
            ? card.Collapsed ? "本文と画像を表示" : "本文と画像を折りたたむ"
            : card.Collapsed ? "全文を表示" : "折りたたむ");
        SetTail(card.Card, message.Role == "user" ? Opposite(side) : side);
        card.Read.Visibility = plan.Unread ? Visibility.Visible : Visibility.Collapsed;
        UpdateBookmarkMark(card.Bookmark, row.Id, row.Bookmarkable);
        card.Back.Visibility = plan.Back ? Visibility.Visible : Visibility.Collapsed;
        FitHistoryHeaderActions(card, width, row.ShowsThreadTitle);
    }

    private static void ConfigureHistoryStack(NativeHistoryStack stack, HistoryPlan plan)
    {
        stack.SetMinimumCardHeight(plan.Minimum);
        stack.SetExpandedCardIndex(plan.ExpandedIndex);
        stack.SetPinFirst(plan.PinFirst);
    }

    private NativeHistoryStack MeasureHistoryPlan(HistoryPlan plan)
    {
        var stack = new NativeHistoryStack();
        ConfigureHistoryStack(stack, plan);
        var minimums = new Dictionary<UIElement, double>();
        foreach (var row in plan.Rows)
        {
            UIElement element;
            if (row.Row.Message is { } message)
            {
                var card = BuildHistoryCard(message, plan.Width, plan.Side, row.Row, probe: true);
                ConfigureHistoryCard(card, row, plan.Width, plan.Side);
                element = card.Card;
                if (row.Minimum > 0) minimums.Add(element, row.Minimum);
            }
            else element = BuildThreadCard(row.Row, plan.LocalYear);
            stack.Children.Add(element);
        }
        stack.SetPreviewMinimums(minimums);
        return stack;
    }

    private void ApplyHistoryPlan(HistoryPlan plan)
    {
        var bodyWidth = plan.Width;
        var side = plan.Side;
        _side = side;
        _historyMaximum = plan.Available;
        _anchorId = plan.Anchor;
        if (plan.ProtectionRecalculated)
        {
            _historyPresentation.RestoreLayout(plan.Policy);
            _historyProtectionDirty = false;
            _protectionBudget = (plan.LayoutAvailable, side);
            _protectionMeasurementKey = (bodyWidth, plan.Dpi.DpiScaleX, plan.Dpi.DpiScaleY, _historyPreviewLines);
        }
        ConfigureHistoryStack(_historyStack, plan);
        _historyUnavailable.Visibility = plan.Hint ? Visibility.Visible : Visibility.Collapsed;
        if (plan.Rows.Length == 0)
        {
            ClearHistory();
            UpdateHistoryArrows();
            return;
        }
        _renderedHistoryStart = plan.First;
        var wanted = _renderedRows = plan.Rows.Select(item => item.Row).ToArray();
        var previewMinimums = new Dictionary<UIElement, double>();
        var byId = wanted.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var retainedCards = _liveHistory.Where(entry => byId.ContainsKey(entry.Key))
            .Select(entry => (UIElement)entry.Value.Card).ToHashSet();
        var localYear = plan.LocalYear;
        foreach (var (id, summary) in _threadCards.ToArray())
        {
            if (byId.GetValueOrDefault(id) == summary.Row &&
                (summary.Row.LatestMessageAt is null || summary.LocalYear == localYear))
                retainedCards.Add(summary.Element);
            else _threadCards.Remove(id);
        }
        for (var i = _historyStack.Children.Count - 1; i >= 0; i--)
            if (!retainedCards.Contains(_historyStack.Children[i]))
                _historyStack.Children.RemoveAt(i);
        foreach (var id in _liveHistory.Keys.Where(id => !byId.ContainsKey(id)).ToArray())
            _liveHistory.Remove(id);
        _renderedKeys.Clear();
        for (var i = 0; i < wanted.Length; i++)
        {
            var row = wanted[i];
            var id = row.Id;
            if (row.Message is not { } message)
            {
                if (!_threadCards.TryGetValue(id, out var summary))
                    _threadCards[id] = summary = (BuildThreadCard(row, localYear), row, localYear);
                PresentationOpacity.SetDimmed(summary.Element, plan.Rows[i].Dimmed, IdleSurfaceOpacity);
                var summaryIndex = _historyStack.Children.IndexOf(summary.Element);
                if (summaryIndex != i)
                {
                    if (summaryIndex >= 0) _historyStack.Children.RemoveAt(summaryIndex);
                    _historyStack.Children.Insert(i, summary.Element);
                }
                continue;
            }
            if (!_liveHistory.TryGetValue(id, out var card) || card.Source != message.Text ||
                card.CloudBodyUnavailable != row.CloudBodyUnavailable ||
                !card.Attachments.SequenceEqual(message.Attachments ?? []))
            {
                if (card is not null) _historyStack.Children.Remove(card.Card);
                card = BuildHistoryCard(message, bodyWidth, side, row);
                _liveHistory[id] = card;
            }
            var rowPlan = plan.Rows[i];
            ConfigureHistoryCard(card, rowPlan, bodyWidth, side);
            if (rowPlan.Minimum > 0) previewMinimums.Add(card.Card, rowPlan.Minimum);
            var existing = _historyStack.Children.IndexOf(card.Card);
            if (existing != i)
            {
                if (existing >= 0) _historyStack.Children.RemoveAt(existing);
                _historyStack.Children.Insert(i, card.Card);
            }
            _renderedKeys.Add(id);
        }
        _historyStack.SetPreviewMinimums(previewMinimums);
        UpdateHistoryArrows();
    }

    private void RenderHistory(double bodyWidth, double available, OverlaySide side, double scale, DpiScale dpi)
    {
        var height = 0.0;
        if (_composerBubble is { Visibility: Visibility.Visible } composer)
        {
            composer.Measure(new Size(bodyWidth + 2 * (BubbleLayout.TailDepth +
                BubbleLayout.FramePadding + BubbleLayout.FrameBorder), available));
            height = composer.DesiredSize.Height;
        }
        _lastConversationPlan = null;
        ApplyHistoryPlan(PlanHistory(bodyWidth, available, side, scale, dpi, height));
    }

    // Preserve title access and established button order at narrow widths;
    // only compact header actions when the body budget actually requires it.
    private static void FitHistoryHeaderActions(HistoryCard card, double bodyWidth, bool titleVisible)
    {
        if (card.Metadata.Parent is not DockPanel heading || heading.Parent is not DockPanel header) return;
        var buttons = header.Children.OfType<Button>().Where(button => button.Visibility == Visibility.Visible).ToArray();
        var target = Math.Clamp((bodyWidth - (titleVisible ? 112 : 80)) / Math.Max(1, buttons.Length) - 4, 18, 32);
        foreach (var button in buttons)
            button.Width = ReferenceEquals(button, card.Bookmark) ? Math.Min(26, target) : target;
        var remaining = bodyWidth - buttons.Sum(button => button.Width + button.Margin.Left + button.Margin.Right);
        card.Metadata.MaxWidth = Math.Max(0, remaining - (titleVisible ? 24 : 0));
    }

    private FrameworkElement BuildThreadCard(HistoryRow row, int? localYear = null) =>
        BuildThreadSummary(row, () => OpenGroupedThread(row.ThreadId), localYear ?? DateTime.Now.Year, _assistantPaper);

    // Shared real summary-card entry, also used by isolated WPF checks before
    // the dependent conversation fixture and its known unrelated failures.
    internal static FrameworkElement BuildThreadSummary(HistoryRow row, Action navigate, int localYear, Brush? paper = null)
    {
        var content = new StackPanel();
        var title = Label(row.Title ?? "スレッド", 13);
        title.FontWeight = FontWeights.SemiBold;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.TextWrapping = TextWrapping.NoWrap;
        var excerpt = Label(row.CloudUnreadOutsideRangeCount > 0
            ? $"取得範囲外の新着 {row.CloudUnreadOutsideRangeCount} 件　{row.Excerpt}"
            : row.Excerpt ?? "", 12);
        excerpt.TextTrimming = TextTrimming.CharacterEllipsis;
        excerpt.TextWrapping = TextWrapping.NoWrap;
        var titleTip = row.CloudThread?.Metadata.Title is null && row.CloudThread is { } unresolved
            ? title.Text + "\nID：" + unresolved.Metadata.Identity.ConversationId : title.Text;
        title.ToolTip = row.CloudSortTimeProvisional ? titleTip + "\n最新発言日時未確認（更新日時による仮の一覧順）" : titleTip;
        if (row.CloudThread is { } cloud)
        {
            var meta = Label(CloudConversationLabels.Subtitle(cloud), 10);
            meta.TextWrapping = TextWrapping.NoWrap;
            meta.TextTrimming = TextTrimming.CharacterEllipsis;
            meta.ToolTip = meta.Text;
            content.Children.Add(meta);
        }
        // All visible summary surfaces, including the date and its separator,
        // open the same thread. An unknown date still consumes no width.
        TextBlock? timeLabel = null;
        if (row.LatestMessageAt is { } actual)
        {
            var heading = new DockPanel { ClipToBounds = true };
            timeLabel = Label(HistoryTimestampText.Summary(actual, localYear) + "　｜　", 12);
            timeLabel.TextWrapping = TextWrapping.NoWrap;
            timeLabel.TextTrimming = TextTrimming.CharacterEllipsis;
            timeLabel.ClipToBounds = true;
            timeLabel.Background = Brushes.Transparent;
            timeLabel.Cursor = Cursors.Hand;
            timeLabel.VerticalAlignment = VerticalAlignment.Stretch;
            timeLabel.ToolTip = HistoryTimestampText.Full(actual);
            DockPanel.SetDock(timeLabel, Dock.Left);
            heading.Children.Add(timeLabel);
            heading.Children.Add(title);
            content.Children.Add(heading);
        }
        else content.Children.Add(title);
        content.Children.Add(excerpt);
        var summary = new DockPanel { ClipToBounds = true };
        var direction = Label("›", 19);
        direction.VerticalAlignment = VerticalAlignment.Center;
        direction.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(direction, Dock.Right);
        summary.Children.Add(direction);
        summary.Children.Add(content);
        var button = new ThreadSummaryButton()
        {
            Content = summary, Background = Brushes.Transparent, Foreground = Ink, BorderBrush = Gold,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Height = row.CloudThread is null ? 48 : 64,
            Padding = new Thickness(8, 4, 8, 4)
        };
        // Implicit styles are looked up by exact control type. Reuse the
        // existing Button resource explicitly for this derived control.
        button.SetResourceReference(FrameworkElement.StyleProperty, typeof(Button));
        DescribeButton(button, (row.Title ?? "スレッド") + "を開く");
        button.Click += (_, _) => navigate();
        // The summary is itself a paper surface. Put the paper behind its
        // clickable content once; an opaque/nested fill would hide the desktop.
        var frame = Frame(button, paper ?? ColorBrush(0xFFF7E5, ConversationPaperAlpha), 3);
        frame.BorderBrush = Gold;
        frame.Margin = new Thickness(7, 0, 7, Gap);
        button.BindSurface(frame);
        return frame;
    }

    private static string HistoryMetadata(ChatMessage message, CloudConversationThread? cloud = null,
        CloudHistoryEntry? entry = null, bool explanation = false)
    {
        var role = cloud is not null
            ? explanation ? CloudConversationLabels.RoleExplanation(cloud, message.Role) : CloudConversationLabels.Role(cloud, message.Role)
            : message.Role == "user" ? "あなた" : message.Role == "assistant" ? "羽衣ちゃん" : "お知らせ";
        var phase = explanation && entry is { Role: "assistant", FinalAssistantAnswer: false }
            ? entry.FinalityKnown == true ? "　途中応答" : "　回答確定未確認" : "";
        var body = explanation && entry is { BodyComplete: false } ? "　本文取得不可" : "";
        return $"{role}{phase}{body}　{HistoryTimestampText.Message(message.CreatedAt)}";
    }

    private void ApplyHistoryHeader(HistoryCard card, HistoryRow row, ChatMessage message)
    {
        card.Metadata.Text = HistoryMetadata(message, row.CloudThread, row.CloudEntry)
            + (row.ShowsThreadTitle ? "　｜　" : "");
        card.Metadata.ToolTip = HistoryMetadata(message, row.CloudThread, row.CloudEntry, explanation: true) +
            (row.Bookmarkable || _bookmarks.Contains(row.Id) ? "\nダブルクリックでブックマーク切替" : "");
        card.Header.Text = row.Title ?? "";
        card.Header.ToolTip = row.CloudThread?.Metadata.Title is null && row.CloudThread is { } unresolved
            ? card.Header.Text + "\nID：" + unresolved.Metadata.Identity.ConversationId : card.Header.Text;
        card.HeaderAction.Visibility = row.ShowsThreadTitle ? Visibility.Visible : Visibility.Collapsed;
        if (row.ShowsThreadTitle)
            DescribeButton(card.HeaderAction, card.Header.Text +
                (InHistoryThreadList || _openedThread is null ? "を開く" : "、スレッド一覧に戻る"));
        if (card.CloudSubtitle is { } subtitle && row.CloudThread is not null)
        {
            subtitle.Text = CloudConversationLabels.HistorySubtitle(row);
            subtitle.ToolTip = subtitle.Text;
        }
    }

    internal event Action<string, MessageAttachment>? SaveHistoryAttachmentRequested;

    internal event Func<string, MessageAttachment, Action, Task<System.Windows.Media.Imaging.BitmapSource?>>? LoadAttachmentPreviewRequested;

    private HistoryCard BuildHistoryCard(ChatMessage message, double bodyWidth, OverlaySide side, HistoryRow historyRow, bool probe = false)
    {
        var user = message.Role == "user";
        var cloudBodyUnavailable = historyRow.CloudBodyUnavailable;
        var header = new DockPanel
        {
            Height = BubbleLayout.HistoryHeader,
            Margin = new Thickness(0, 0, 0, BubbleLayout.HistoryHeaderGap),
            Background = Brushes.Transparent
        };
        var back = SymbolButton("‹", "スレッド一覧に戻る", CloseThread);
        back.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(back, Dock.Left);
        header.Children.Add(back);
        var copy = SymbolButton("⧉", "この発言の全文をコピー", () => Copy(message.Text));
        if (cloudBodyUnavailable) copy.Visibility = Visibility.Collapsed;
        var read = SymbolButton("✓", "この回答を既読にする", () => MarkHistoryCardRead(message.Id));
        read.Visibility = Visibility.Collapsed;
        var bookmark = SymbolButton("☆", "ブックマークに追加", () => ToggleBookmark(message.Id));
        UpdateBookmarkMark(bookmark, message.Id, historyRow.Bookmarkable);
        var disclosure = SymbolButton(DisclosureStateGlyph(false), "全文を表示", () =>
        {
            if (_liveHistory.TryGetValue(message.Id, out var card))
                SetHistoryCollapsed(message.Id, !card.Collapsed);
        });
        var format = SymbolButton("{ }", "原文を表示", () =>
        {
            using var observation = BeginUserPresentationChange();
            if (!_liveHistory.TryGetValue(message.Id, out var card) || card.Collapsed ||
                card.Formatted is null || !_historyStack.Offers(card.Card))
                return;
            if (!_historySourceViews.Remove(message.Id)) _historySourceViews.Add(message.Id);
            RequestArrange();
        });
        format.Visibility = Visibility.Collapsed;
        var imageDisclosure = message.Attachments?.Any(CanPreviewAttachment) == true
            ? AttachmentIconButton("\uE8B9", "画像だけ展開する")
            : null;
        if (imageDisclosure is not null)
        {
            imageDisclosure.Visibility = Visibility.Collapsed;
            imageDisclosure.Click += (_, e) => { e.Handled = true; ToggleHistoryImages(message.Id); };
        }
        // All right-side actions share the same typed placement definition.
        // Dock.Right consumes the outer edge first, so insert in reverse.
        var headerActions = new Dictionary<HistoryHeaderAction, Button?>
        {
            [HistoryHeaderAction.Read] = read,
            [HistoryHeaderAction.Format] = format,
            [HistoryHeaderAction.Images] = imageDisclosure,
            [HistoryHeaderAction.Disclosure] = disclosure,
            [HistoryHeaderAction.Bookmark] = bookmark,
            [HistoryHeaderAction.Copy] = copy
        };
        foreach (var action in HistoryHeaderOrder.LeftToRight(
            headerActions.Where(pair => pair.Value is not null).Select(pair => pair.Key)).Reverse())
        {
            var button = headerActions[action]!;
            DockPanel.SetDock(button, Dock.Right);
            header.Children.Add(button);
        }
        static TextBlock HeaderLabel(string text) => new()
        {
            Text = text, FontSize = 12, FontFamily = new FontFamily("Yu Gothic UI, Meiryo"),
            Foreground = Ink, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
            TextAlignment = TextAlignment.Left, ClipToBounds = true
        };
        var heading = new DockPanel { ClipToBounds = true };
        var metadata = HeaderLabel(HistoryMetadata(message));
        DockPanel.SetDock(metadata, Dock.Left);
        heading.Children.Add(metadata);
        var label = HeaderLabel("");
        var headerAction = ActionButton("");
        headerAction.Click += (_, e) =>
        {
            e.Handled = true;
            ActivateHistoryTitle(message.Id);
        };
        foreach(var navigationControl in new Button?[] { back, disclosure, format, imageDisclosure, headerAction })
            if (navigationControl is not null) MarkHistoryMotionControl(navigationControl);
        headerAction.ClipToBounds = true;
        headerAction.Content = label;
        headerAction.Margin = new Thickness(0);
        headerAction.Padding = new Thickness(0);
        headerAction.Background = Brushes.Transparent;
        headerAction.HorizontalAlignment = HorizontalAlignment.Left;
        headerAction.HorizontalContentAlignment = HorizontalAlignment.Left;
        heading.Children.Add(headerAction); // the same title row and font as a Dot thread
        TextBlock? cloudSubtitle = null;
        if (historyRow.CloudThread is not null)
        {
            cloudSubtitle = Label("", 10);
            cloudSubtitle.TextWrapping = TextWrapping.NoWrap;
            cloudSubtitle.TextTrimming = TextTrimming.CharacterEllipsis;
            cloudSubtitle.Height = BubbleLayout.CloudMetadataHeight;
        }
        header.Children.Add(heading);
        var body = HistoryBodyBox();
        body.Text = message.Text;
        body.Width = body.MaxWidth = bodyWidth;
        var content = new DockPanel();
        var cardHeader = header;
        if (cloudSubtitle is not null)
        {
            cardHeader = new DockPanel();
            DockPanel.SetDock(cloudSubtitle, Dock.Top);
            cardHeader.Children.Add(cloudSubtitle);
            cardHeader.Children.Add(header);
        }
        DockPanel.SetDock(cardHeader, Dock.Top);
        content.Children.Add(cardHeader);
        UniformGrid? attachmentStrip = null;
        var attachmentPreviews = new List<HistoryAttachmentPreview>();
        if (message.Attachments is { Count: > 0 } attachments)
        {
            var files = new StackPanel();
            foreach (var attachment in attachments)
            {
                var row = new DockPanel { Height = HistoryAttachmentRowHeight - 3, Margin = new Thickness(0, 3, 0, 0) };
                var size = $"{attachment.Length:N0} B";
                var save = AttachmentIconButton("\uE896", attachment.Name + "（" + size + "）をダウンロード");
                save.Click += (_, args) =>
                {
                    args.Handled = true;
                    SaveHistoryAttachmentRequested?.Invoke(message.Id, attachment);
                };
                DockPanel.SetDock(save, Dock.Right);
                row.Children.Add(save);
                if (CanPreviewAttachment(attachment))
                {
                    var image = new Image { Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
                    System.Windows.Automation.AutomationProperties.SetName(image, attachment.Name);
                    var feedback = Label("画像を読み込み中…", 11);
                    feedback.VerticalAlignment = VerticalAlignment.Center;
                    feedback.TextAlignment = TextAlignment.Center;
                    var cell = new Grid { Margin = new Thickness(2), ClipToBounds = true, ToolTip = attachment.Name };
                    cell.Children.Add(image);
                    cell.Children.Add(feedback);
                    attachmentPreviews.Add(new(attachment, image, feedback));
                    attachmentStrip ??= new UniformGrid { Rows = 1, Visibility = Visibility.Collapsed };
                    attachmentStrip.Children.Add(cell);
                }
                var name = Label(attachment.Name + "　" + size, 12);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.TextWrapping = TextWrapping.NoWrap;
                name.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(name);
                files.Children.Add(row);
            }
            if (attachmentStrip is not null)
                files.Children.Add(attachmentStrip);
            DockPanel.SetDock(files, Dock.Bottom);
            content.Children.Add(files);
        }
        content.Children.Add(body);
        var bubble = Bubble(content, user ? _userPaper : _assistantPaper, user ? Opposite(side) : side);
        bubble.Margin = new Thickness(0, 0, 0, Gap);
        var gesture = probe ? null : TrackHistoryClick(bubble, cardHeader, headerAction, bookmark, message.Id);
        var card = new HistoryCard(bubble, content, read, bookmark, body, disclosure, format, back, metadata, label, headerAction, message.Text)
        {
            Gesture = gesture,
            CloudSubtitle = cloudSubtitle,
            CloudBodyUnavailable = cloudBodyUnavailable,
            AttachmentDisclosure = imageDisclosure, AttachmentStrip = attachmentStrip,
            AttachmentPreviews = attachmentPreviews, Attachments = message.Attachments ?? []
        };
        ApplyHistoryHeader(card, historyRow, message);
        return card;
    }

    private static void RenderHistoryBody(HistoryCard card, HistoryExcerpt? preview, double width, bool showSource)
    {
        if (preview is null && !card.TriedFormatting)
        {
            card.TriedFormatting = true;
            if (HistoryMarkdown.TryCreateDocument(card.Source, out var hasLinks) is { } document)
            {
                card.Formatted = new ConversationRichTextBox
                {
                    Document = document, IsReadOnly = true, IsDocumentEnabled = hasLinks,
                    FontFamily = card.Plain.FontFamily, FontSize = card.Plain.FontSize,
                    Foreground = card.Plain.Foreground, Background = Brushes.Transparent,
                    Padding = new Thickness(0), BorderThickness = new Thickness(0),
                    UseLayoutRounding = true, ClipToBounds = true,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
                };
            }
        }

        var target = preview is null && !showSource && card.Formatted is { } rich
            ? (TextBoxBase)rich : card.Plain;
        target.Width = target.MaxWidth = width;
        if (target is TextBox plain)
        {
            var text = preview?.Text ?? card.Source;
            if (plain.Text != text)
            {
                plain.Text = text;
                plain.ScrollToHome();
            }
            plain.VerticalScrollBarVisibility = preview is null ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled;
        }
        if (!ReferenceEquals(card.Body, target))
        {
            card.Content.Children.RemoveAt(card.Content.Children.Count - 1);
            card.Content.Children.Add(target);
            target.ScrollToHome();
        }
        card.Format.Visibility = preview is null && card.Formatted is not null ? Visibility.Visible : Visibility.Collapsed;
        DescribeButton(card.Format, showSource ? "書式付きで表示" : "原文を表示");
    }

    // Scope is determined from the current projected row, never the incoming
    // message title or a saved bookmark body. The normal thread entry retains
    // the authorized cloud catalog, history request and destination contracts.
    private bool InHistoryThreadList =>
        ConversationHistory.IsThreadCardList(BookmarkViewOpen, _chronological, _openedThread);
    private string? GroupedCardThread(string messageId) =>
        ConversationHistory.ThreadCardTarget(_history, messageId, BookmarkViewOpen, _chronological,
            _openedThread, ContainsThread);

    private void OpenGroupedThread(string? threadId, string? messageId = null)
    {
        using var observation = BeginUserPresentationChange();
        if (!_closing && !_composing && InHistoryThreadList && threadId is not null && ContainsThread(threadId))
            OpenThread(threadId, detailEnd: messageId);
    }

    private void ActivateHistoryTitle(string messageId)
    {
        if (InHistoryThreadList) OpenGroupedThread(GroupedCardThread(messageId), messageId);
        else NavigateThreadTitle(_historyById.GetValueOrDefault(messageId)?.Thread?.ThreadId);
    }

    private void ActivateHistoryCard(string messageId,long inputAt)
    {
        using var observation = BeginUserPresentationChange(inputAt);
        if (_composing) return;
        if (GroupedCardThread(messageId) is { } threadId)
            OpenGroupedThread(threadId, messageId);
        else SetHistoryCollapsed(messageId, false);
    }

    private static bool IsHistoryCardGestureExcluded(DockPanel bubble, DockPanel header, object? source)
    {
        for (var child = source as DependencyObject; child is not null && child != bubble;)
        {
            // Header metadata and blanks must not fall through to the body gesture.
            if (child == header || child is ButtonBase or System.Windows.Documents.Hyperlink) return true;
            child = child is Visual ? VisualTreeHelper.GetParent(child)
                : child is FrameworkContentElement content ? content.Parent : null;
        }
        return false;
    }

    private HistoryCardClickTracker.Target TrackHistoryClick(DockPanel bubble, DockPanel header, Button title, Button bookmark, string id)
    {
        var target = new HistoryCardClickTracker.Target(bubble, header, title, () => GroupedCardThread(id),
            () => !_closing && HistoryOpen && Conversation.IsVisible && !_historyReadMaskedByRetreat &&
                _liveHistory.TryGetValue(id, out var card) && ReferenceEquals(card.Card, bubble) &&
                _historyStack.Offers(card.Card),
            () => bookmark.IsEnabled, source => IsHistoryCardGestureExcluded(bubble, header, source),
            inputAt => ActivateHistoryCard(id,inputAt), () => ToggleBookmark(id));
        bubble.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, e) =>
            _historyCardClicks.PreviewPress(target, e, e.OriginalSource, e.GetPosition(bubble), e.ClickCount, Keyboard.Modifiers)), true);
        bubble.AddHandler(UIElement.PreviewMouseMoveEvent, new MouseEventHandler((_, e) =>
            _historyCardClicks.Move(target, e.GetPosition(bubble), e.LeftButton == MouseButtonState.Pressed)), true);
        bubble.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, e) =>
            _historyCardClicks.Release(target, e.OriginalSource, e.GetPosition(bubble), Keyboard.Modifiers)), true);
        bubble.MouseLeave += (_, _) => _historyCardClicks.Leave(target);
        return target;
    }

    private static bool IsWheelOver(UIElement element, MouseWheelEventArgs e) =>
        e.OriginalSource is Visual source
            ? ReferenceEquals(source, element) || element.IsAncestorOf(source)
            : element.IsMouseOver;

    private static bool ScrollBody(TextBoxBase box, int wheelDelta)
    {
        var maximum = box.ExtentHeight - box.ViewportHeight;
        if (wheelDelta == 0 || !double.IsFinite(maximum) || maximum <= .01)
            return false;
        var offset = box.VerticalOffset;
        var next = Math.Clamp(offset - wheelDelta * (48.0 / 120), 0, maximum);
        if (Math.Abs(next - offset) <= .01)
            return false;
        box.ScrollToVerticalOffset(next);
        return true;
    }

    public void RequestArrange()
    {
        if (!_attached || _closing || _arrangeQueued) return;
        _arrangeQueued = true;
        _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _arrangeQueued = false;
            Arrange();
        }));
    }

    public void Arrange()
    {
        if (!_attached || _closing || _arranging) return;
        _arranging = true;
        try
        {
            var ownerScale = NativeDesktop.Scale(_owner);
            var area = NativeDesktop.WorkArea(_owner);
            var anchor = NativeDesktop.Bounds(_owner);
            int Px(double dip) => Math.Max(1, (int)Math.Ceiling(dip * ownerScale));
            var gap = Px(8);
            var zone = OverlayLayout.ConversationZone(area, anchor, ownerScale);
            var margin = Math.Max(1, (int)Math.Floor(10 * ownerScale));
            var fullHeight = Math.Max(1, area.Height - 2 * margin);
            if (ConversationOpen)
            {
                var expanded = HistoryOpen && BubbleLayout.Vertical(zone.Side) && zone.Bounds.Height < fullHeight
                    ? zone with { Bounds = zone.Bounds with { Y = area.Y + margin, Height = fullHeight } }
                    : (OverlayPlacement?)null;
                (ConversationPlan Plan, double Scale, (int Width, int Height) Size) Prepare(OverlayPlacement target, bool probe)
                {
                    var realized = Conversation.IsVisible && NativeDesktop.Bounds(Conversation) == target.Bounds;
                    var scale = realized ? NativeDesktop.Scale(Conversation) : ownerScale;
                    var size = realized ? NativeDesktop.ClientSize(Conversation) : (target.Bounds.Width, target.Bounds.Height);
                    var dpi = VisualTreeHelper.GetDpi(realized ? Conversation : _owner);
                    return (PlanConversation(target, fullHeight, scale, size.Width, size.Height, dpi, probe), scale, size);
                }
                var selected = OverlayLayout.ChooseConversationPlan(zone, expanded, Prepare,
                    candidate => candidate.Plan.BottomShortage > 1);
                zone = selected.Plan.Zone;
                PublishConversation(selected.Plan);
                PublishSurface(Conversation, zone.Bounds);
                var nativeScale = NativeDesktop.Scale(Conversation);
                var nativeSize = NativeDesktop.ClientSize(Conversation);
                if (nativeScale != selected.Scale || nativeSize != selected.Size)
                {
                    // Native realization gives new metrics, not another
                    // preferred/expanded trial; correction is bounded to one.
                    PublishConversation(PlanConversation(zone, fullHeight, nativeScale, nativeSize.Width,
                        nativeSize.Height, VisualTreeHelper.GetDpi(Conversation), false));
                }
            }
            else
            {
                _lastConversationPlan = null;
                PublishSurface(Conversation, null);
            }

            // There is no hover menu or invisible reservation for it. Put
            // status directly next to the mascot, below if the work area permits.
            ScreenRect? statusPlan = null;
            if (Wants(Status))
            {
                var statusWidth = OverlayLayout.StatusWidth(area, anchor);
                _statusContent.Measure(new Size(Math.Max(1, statusWidth / ownerScale - 18), double.PositiveInfinity));
                var statusHeight = Math.Min(area.Height, Px(Math.Max(46, _statusContent.DesiredSize.Height + 18)));
                // Do not cover an open conversation to fit status. The context menu
                // still exposes full diagnostics when a nearby slot is unavailable.
                statusPlan = OverlayLayout.StatusPlacement(area, anchor, zone, statusWidth, statusHeight, gap,
                    Conversation.IsVisible);
            }
            PublishSurface(Status, statusPlan);
        }
        finally { _arranging = false; }
        QueueHistoryDisplayCommit();
    }

    private sealed record ComposerPlan(bool Requested, bool Visible, bool CannotFit, double AttachmentHeight,
        double FeedbackHeight, double TextHeight, string Text, string Feedback, bool FeedbackVisible,
        bool MetadataVisible, bool AttachmentsVisible);
    private sealed record ConversationPlan(OverlayPlacement Zone, bool HistoryRequested, double Width, double MaxHeight, double BodyWidth,
        double WorkAreaHistoryBudget, double MinimumComposerHeight, ComposerPlan Composer, HistoryPlan History,
        string Hint, bool PersistentHint, string? HintTooltip, double BottomShortage);
    private ConversationPlan? _lastConversationPlan;
    private long _conversationPlanApplications;

    private ConversationPlan PlanConversation(OverlayPlacement zone, int fullHeight, double scale,
        int clientWidth, int clientHeight, DpiScale dpi, bool probeShortage)
    {
        var width = BubbleLayout.ClientDip(zone.Bounds.Width, clientWidth, scale);
        var maxHeight = BubbleLayout.ClientDip(zone.Bounds.Height, clientHeight, scale);
        var bodyWidth = BubbleLayout.BodyWidth(width, scale);
        var vertical = BubbleLayout.Vertical(zone.Side);
        var metadata = _composerCloudMetadata.Visibility == Visibility.Visible;
        var feedbackVisible = SendFeedbackText.Visibility == Visibility.Visible;
        var composerChrome = (vertical ? 84.0 : 72.0) + _composerTitleBar.Height + _composerTitleBar.Margin.Bottom
            + (metadata ? BubbleLayout.RoundUp(BubbleLayout.CloudMetadataHeight, scale) : 0);
        var available = BubbleLayout.ConversationBodyBudget(maxHeight, NavHeight, scale);
        var workAreaBudget = BubbleLayout.ConversationBodyBudget(fullHeight / scale, NavHeight, scale);
        var minimumComposer = composerChrome + 44 +
            Math.Min(_draftAttachmentRows.Children.Count * DraftAttachmentRowHeight, DraftAttachmentRowHeight) +
            (feedbackVisible ? 38 : 0) + Gap;
        var composer = new ComposerPlan(ComposerOpen, false, false, 0, 0, 0, MessageInput.Text, SendFeedbackText.Text,
            feedbackVisible, metadata, _draftAttachmentList.Visibility == Visibility.Visible);
        var minimumLine = bodyWidth >= BubbleLayout.MinimumBodyWidth ? 44 : double.PositiveInfinity;
        if (ComposerOpen && available >= composerChrome + minimumLine)
        {
            var spare = Math.Max(0, available - composerChrome - minimumLine);
            var desiredAttachments = _draftAttachmentRows.Children.Count * DraftAttachmentRowHeight;
            var firstAttachmentRow = Math.Min(desiredAttachments, DraftAttachmentRowHeight);
            var feedback = feedbackVisible ? Math.Min(38.0, Math.Max(0, spare - firstAttachmentRow)) : 0;
            var attachments = Math.Min(desiredAttachments, Math.Max(0, spare - feedback));
            var historyReserve = HistoryOpen && _history.Length != 0
                ? (_openedThread is not null && CloudThread(_openedThread) is not null
                    ? BubbleLayout.CloudHistoryChrome(zone.Side, Gap, scale)
                    : BubbleLayout.HistoryChrome(zone.Side, Gap, scale)) + minimumLine + 1 / scale
                : 0;
            var maxText = BubbleLayout.ComposerBodyBudget(available, composerChrome + attachments,
                feedback, minimumLine, historyReserve, scale);
            composer = composer with { Visible = maxText >= minimumLine, CannotFit = maxText < minimumLine,
                AttachmentHeight = attachments, FeedbackHeight = feedback, TextHeight = maxText };
        }

        var probe = BuildComposerProbe(composer, bodyWidth, zone.Side);
        var composerHeight = 0.0;
        if (probe is not null)
        {
            probe.UseLayoutRounding = true;
            VisualTreeHelper.SetRootDpi(probe, dpi);
            probe.Measure(new Size(bodyWidth + 2 * (BubbleLayout.TailDepth +
                BubbleLayout.FramePadding + BubbleLayout.FrameBorder), available));
            composerHeight = probe.DesiredSize.Height;
        }
        var history = PlanHistory(bodyWidth, available, zone.Side, scale, dpi, composerHeight);
        var persistentHint = HistoryOpen && OpenedCloudHasGap;
        var hint = BookmarkViewOpen && _history.Length == 0
            ? "表示できるブックマークはありません（未取得・認可未確認の発言は表示しません）。"
            : OpenedCloudNotice() ?? "右クリックで入力を閉じると履歴を表示できます。";
        var tooltip = persistentHint ? _cloudStates.FirstOrDefault(s => s.ThreadId == _openedThread)?.Notice : null;
        var shortage = 0.0;
        if (probeShortage)
        {
            var stack = MeasureHistoryPlan(history);
            var root = new NativeConversationLayout { History = stack, UseLayoutRounding = true };
            TextElement.SetFontFamily(root, Conversation.FontFamily);
            TextElement.SetFontSize(root, Conversation.FontSize);
            VisualTreeHelper.SetRootDpi(root, dpi);
            var hintProbe = Label(hint, _historyUnavailable.FontSize);
            hintProbe.Margin = _historyUnavailable.Margin;
            hintProbe.Padding = _historyUnavailable.Padding;
            hintProbe.Visibility = history.Hint ? Visibility.Visible : Visibility.Collapsed;
            var navigation = new Border { Height = NavHeight };
            root.Children.Add(stack);
            root.Children.Add(hintProbe);
            root.Children.Add(navigation);
            root.Hint = hintProbe;
            root.Navigation = navigation;
            if (probe is not null)
            {
                root.Children.Add(probe);
                root.Composer = probe;
            }
            root.SetShowHintWithHistory(persistentHint);
            root.SetWorkAreaHistoryBudget(workAreaBudget);
            root.SetMinimumComposerHeight(minimumComposer);
            root.SetClientBudget(width, maxHeight);
            root.Measure(new Size(width, maxHeight));
            shortage = stack.BottomShortage;
        }
        return new(zone, HistoryOpen, width, maxHeight, bodyWidth, workAreaBudget, minimumComposer, composer, history,
            hint, persistentHint, tooltip, shortage);
    }

    private DockPanel? BuildComposerProbe(ComposerPlan plan, double width, OverlaySide side)
    {
        if (!plan.Visible) return null;
        var content = new DockPanel();
        void Add(UIElement element, Dock dock)
        {
            DockPanel.SetDock(element, dock);
            content.Children.Add(element);
        }
        // Fixed geometry is shared with the real editor; text wrapping uses
        // the same body box, without the live input events or caret.
        if (plan.MetadataVisible)
            Add(new Border { Height = _composerCloudMetadata.Height }, Dock.Top);
        Add(new Border { Height = _composerTitleBar.Height, Margin = _composerTitleBar.Margin }, Dock.Top);
        if (plan.FeedbackVisible)
        {
            var feedback = Label(plan.Feedback, SendFeedbackText.FontSize);
            feedback.FontFamily = SendFeedbackText.FontFamily;
            feedback.Margin = SendFeedbackText.Margin;
            feedback.Padding = SendFeedbackText.Padding;
            feedback.MaxHeight = plan.FeedbackHeight;
            feedback.TextTrimming = SendFeedbackText.TextTrimming;
            Add(feedback, Dock.Top);
        }
        Add(new Border { Height = 34, Margin = new Thickness(0, 5, 0, 0) }, Dock.Bottom);
        if (plan.AttachmentsVisible)
            Add(new Border { Height = plan.AttachmentHeight, Width = width }, Dock.Bottom);
        var editor = BodyBox();
        editor.Text = plan.Text;
        editor.Width = editor.MaxWidth = width;
        editor.MinHeight = 44;
        editor.MaxHeight = plan.TextHeight;
        content.Children.Add(editor);
        var bubble = Bubble(content, _userPaper, Opposite(side));
        bubble.Margin = new Thickness(0, 0, 0, Gap);
        return bubble;
    }

    private static bool EquivalentHistory(HistoryPlan a, HistoryPlan b) =>
        a.Width == b.Width && a.Available == b.Available && a.Side == b.Side && a.Scale == b.Scale &&
        a.Dpi.DpiScaleX == b.Dpi.DpiScaleX && a.Dpi.DpiScaleY == b.Dpi.DpiScaleY &&
        a.Minimum == b.Minimum && a.Anchor == b.Anchor && a.First == b.First &&
        a.ExpandedIndex == b.ExpandedIndex && a.PinFirst == b.PinFirst && a.Hint == b.Hint &&
        a.LayoutAvailable == b.LayoutAvailable && a.LocalYear == b.LocalYear &&
        a.Policy.Oldest == b.Policy.Oldest && a.Policy.Protected.SetEquals(b.Policy.Protected) &&
        a.Policy.Open.SetEquals(b.Policy.Open) && a.Policy.Manual.SetEquals(b.Policy.Manual) &&
        a.Rows.SequenceEqual(b.Rows);

    private void PublishConversation(ConversationPlan plan)
    {
        var previous = _lastConversationPlan;
        if (previous is not null && (!_historyProtectionDirty || plan.History.Rows.Length == 0) &&
            _anchorId == plan.History.Anchor && previous.Zone == plan.Zone && previous.HistoryRequested == plan.HistoryRequested &&
            previous.Width == plan.Width && previous.MaxHeight == plan.MaxHeight &&
            previous.BodyWidth == plan.BodyWidth && previous.WorkAreaHistoryBudget == plan.WorkAreaHistoryBudget &&
            previous.MinimumComposerHeight == plan.MinimumComposerHeight && previous.Composer == plan.Composer &&
            previous.Hint == plan.Hint && previous.PersistentHint == plan.PersistentHint &&
            previous.HintTooltip == plan.HintTooltip && EquivalentHistory(previous.History, plan.History))
            return;

        _conversationPlanApplications++;
        _conversationRoot.SetWorkAreaHistoryBudget(plan.WorkAreaHistoryBudget);
        _conversationRoot.SetMinimumComposerHeight(plan.MinimumComposerHeight);
        var composer = plan.Composer;
        if (composer.Visible)
        {
            _draftAttachmentList.Height = composer.AttachmentHeight;
            _draftAttachmentList.Width = plan.BodyWidth;
            SendFeedbackText.MaxHeight = composer.FeedbackHeight;
            MessageInput.Width = MessageInput.MaxWidth = plan.BodyWidth;
            MessageInput.MaxHeight = composer.TextHeight;
            SendFeedbackText.ToolTip = SendFeedbackText.Text;
            if (_composerBubble is null)
            {
                _composerBubble = Bubble(_composerBody, _userPaper, Opposite(plan.Zone.Side));
                _conversationRoot.Children.Insert(_conversationRoot.Children.IndexOf(_navFrame), _composerBubble);
                _conversationRoot.Composer = _composerBubble;
            }
            else SetTail(_composerBubble, Opposite(plan.Zone.Side));
            _composerBubble.Visibility = Visibility.Visible;
            _composerBubble.Margin = new Thickness(0, 0, 0, Gap);
        }
        else if (_composerBubble is not null)
            _composerBubble.Visibility = Visibility.Collapsed;
        if (composer.CannotFit)
        {
            SendFeedbackText.Text = "入力を表示できる領域を確保してから開き直してください。下書きは保持しています。";
            SendFeedbackText.Visibility = Visibility.Visible;
        }
        _conversationRoot.SetShowHintWithHistory(plan.PersistentHint);
        _historyUnavailable.Text = plan.Hint;
        _historyUnavailable.Background = plan.PersistentHint ? _assistantPaper : null;
        _historyUnavailable.ToolTip = plan.HintTooltip;
        ApplyHistoryPlan(plan.History);
        UpdateHistoryComposerShortcut();
        _navFrame.Width = Math.Min(plan.Width, NavWidth);
        _navFrame.HorizontalAlignment = _side == OverlaySide.Left ? HorizontalAlignment.Right
            : _side == OverlaySide.Right ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        _conversationRoot.SetClientBudget(plan.Width, plan.MaxHeight);
        _conversationRoot.Measure(new Size(plan.Width, plan.MaxHeight));
        _lastConversationPlan = plan;
    }

    public void SetTopmost(bool enabled)
    {
        foreach (var window in _windows) window.Topmost = enabled;
    }

    // The owner and Application.Shutdown close the owned windows. Do not call
    // Window.Close again on each child from inside the owner's Closing event.
    public void PrepareForShutdown()
    {
        _closing = true;
        _requested.Clear();
        LeaveHistoryDisplay();
        _visibility = default;
        _wheelRemainder = 0;
    }

    private Window Surface(string title, UIElement content, Action onClose)
    {
        var window = new Window
        {
            Title = "羽衣ちゃん - " + title, Width = 320, Height = 120,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true,
            Background = Brushes.Transparent, ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            FontFamily = new FontFamily("Yu Gothic UI, Meiryo"), FontSize = 14,
            UseLayoutRounding = true, Content = content
        };
        window.Closing += (_, e) =>
        {
            if (_closing) return;
            e.Cancel = true;
            window.Dispatcher.BeginInvoke(onClose);
        };
        return window;
    }

    private double PositionAt(Window window, ScreenRect rect)
    {
        _ = NativeDesktop.Handle(window);
        if (window == Status && _hooked.Add(window))
            NativeDesktop.PreventMouseActivation(window);
        // Moving the HWND can change its effective DPI. Convert the final
        // rectangle to WPF dimensions using the destination, not the owner.
        NativeDesktop.SetBounds(window, rect);
        var dpi = NativeDesktop.Scale(window);
        if (Math.Abs(window.Width - rect.Width / dpi) > .001) window.Width = rect.Width / dpi;
        if (Math.Abs(window.Height - rect.Height / dpi) > .001) window.Height = rect.Height / dpi;
        NativeDesktop.SetBounds(window, rect);
        return dpi;
    }

    private void PublishSurface(Window window, ScreenRect? bounds)
    {
        if (bounds is { } rect) ShowAt(window, rect);
        else HideIfVisible(window);
    }

    private void ShowAt(Window window, ScreenRect rect)
    {
        // An unchanged, already-visible surface requires no repeated WPF layout.
        if (window.IsVisible && NativeDesktop.Bounds(window) == rect)
            return;
        PositionAt(window, rect);
        if (!window.IsVisible)
        {
            window.Show();
            // WPF may amend the initial DPI and HWND bounds on Show.
            PositionAt(window, rect);
        }
    }

    private static void HideIfVisible(Window window)
    {
        if (window.IsVisible) window.Hide();
    }

    private static OverlaySide Opposite(OverlaySide side) => side switch
    {
        OverlaySide.Left => OverlaySide.Right,
        OverlaySide.Right => OverlaySide.Left,
        OverlaySide.Above => OverlaySide.Below,
        _ => OverlaySide.Above
    };

    private static DockPanel Bubble(UIElement content, Brush paper, OverlaySide side)
    {
        var root = new DockPanel();
        var tail = new Polygon { Fill = paper, Stroke = Gold, StrokeThickness = 1 };
        root.Children.Add(tail);
        root.Children.Add(Frame(content, paper, BubbleLayout.FramePadding));
        SetTail(root, side);
        return root;
    }

    private static void SetTail(DockPanel root, OverlaySide side)
    {
        if (root.Tag is OverlaySide previous && previous == side) return;
        root.Tag = side;
        var tail = (Polygon)root.Children[0];
        // Keep the established DockPanel measurement and leave an equal gutter
        // opposite the ornament. Only the tail switches sides, not the frame.
        var frame = (Border)root.Children[1];
        var depth = BubbleLayout.TailDepth;
        frame.Margin = side switch
        {
            OverlaySide.Right => new Thickness(0, 0, depth, 0),
            OverlaySide.Left => new Thickness(depth, 0, 0, 0),
            _ => new Thickness(depth, 0, depth, 0)
        };
        tail.HorizontalAlignment = HorizontalAlignment.Center;
        tail.VerticalAlignment = VerticalAlignment.Center;
        tail.Stretch = Stretch.Fill;
        tail.Width = depth;
        tail.Height = 20;
        switch (side)
        {
            case OverlaySide.Right:
                DockPanel.SetDock(tail, Dock.Left);
                tail.Points = new PointCollection { new(12, 0), new(0, 10), new(12, 20) };
                break;
            case OverlaySide.Left:
                DockPanel.SetDock(tail, Dock.Right);
                tail.Points = new PointCollection { new(0, 0), new(12, 10), new(0, 20) };
                break;
            case OverlaySide.Above:
                DockPanel.SetDock(tail, Dock.Bottom);
                tail.Width = 20;
                tail.Height = depth;
                tail.Points = new PointCollection { new(0, 0), new(10, 12), new(20, 0) };
                break;
            default:
                DockPanel.SetDock(tail, Dock.Top);
                tail.Width = 20;
                tail.Height = depth;
                tail.Points = new PointCollection { new(0, 12), new(10, 0), new(20, 12) };
                break;
        }
    }

    private static SolidColorBrush ColorBrush(uint rgb, byte alpha = 255) => new SolidColorBrush(Color.FromArgb(
        alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    private static TextBlock Label(string text, double fontSize = 14) => new()
    {
        Text = text, FontSize = fontSize, FontFamily = new FontFamily("Yu Gothic UI, Meiryo"),
        TextWrapping = TextWrapping.Wrap, Foreground = Ink
    };

    private static TextBox HistoryBodyBox()
    {
        var body = BodyBox();
        body.IsReadOnly = true;
        return body;
    }

    private static TextBox BodyBox()
    {
        var body = new ConversationTextBox();
        body.TextWrapping = TextWrapping.Wrap;
        body.AcceptsReturn = true;
        body.FontSize = 14;
        body.FontFamily = new FontFamily("Yu Gothic UI, Meiryo");
        body.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        body.UseLayoutRounding = true;
        body.ClipToBounds = true;
        body.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        body.Background = Brushes.Transparent;
        body.Foreground = Ink;
        body.BorderThickness = new Thickness(0);
        body.Padding = new Thickness(0);
        return body;
    }

    private static void StyleButton(ButtonBase button, string text)
    {
        button.Template = (ControlTemplate)Application.Current.FindResource("OverlayButtonTemplate");
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        ToolTipService.SetShowOnDisabled(button, true);
        button.Content = text;
        button.FontSize = 12;
        button.Padding = new Thickness(5, 3, 5, 3);
        button.Margin = new Thickness(2);
        button.Background = ActionPaper;
        button.Foreground = Ink;
        button.BorderThickness = new Thickness(0);
        button.Cursor = Cursors.Hand;
        button.Focusable = false;
    }

    private static Button ActionButton(string text, Action? action = null)
    {
        var button = new Button();
        StyleButton(button, text);
        if (action is not null) button.Click += (_, _) => action();
        return button;
    }

    private static Button SymbolButton(string symbol, string description, Action? action = null)
    {
        var button = ActionButton(symbol, action);
        button.FontFamily = new FontFamily("Segoe UI Symbol, Yu Gothic UI");
        button.FontSize = 15;
        button.Width = 32;
        button.Padding = new Thickness(0);
        DescribeButton(button, description);
        return button;
    }

    private static Button AttachmentIconButton(string glyph, string description)
    {
        var button = SymbolButton(glyph, description);
        button.FontFamily = new FontFamily("Segoe MDL2 Assets, Segoe UI Symbol");
        return button;
    }

    // The chevron describes current state; the tooltip describes the click.
    private static string DisclosureStateGlyph(bool expanded) => expanded ? "⌄" : "⌃";

    private static void DescribeButton(ButtonBase button, string description)
    {
        button.ToolTip = description;
        System.Windows.Automation.AutomationProperties.SetName(button, description);
    }

    private static RepeatButton Repeat(string text)
    {
        var button = new RepeatButton { Delay = 350, Interval = 120 };
        StyleButton(button, text);
        return button;
    }

    private static Border Frame(UIElement child, Brush background, double padding) => new()
    {
        Background = background, BorderBrush = Gold, BorderThickness = new Thickness(BubbleLayout.FrameBorder),
        CornerRadius = new CornerRadius(11), Padding = new Thickness(padding), Child = child
    };

    private static void AddColumns(Grid grid, params double[] widths)
    {
        foreach (var width in widths)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width < 0
                ? new GridLength(-width, GridUnitType.Star) : new GridLength(width) });
    }

    private static void Put(Grid grid, UIElement child, int column)
    {
        Grid.SetColumn(child, column);
        grid.Children.Add(child);
    }

    private static void Copy(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show("クリップボードを使用できません。再試行してください。", "羽衣ちゃん");
        }
    }
}
