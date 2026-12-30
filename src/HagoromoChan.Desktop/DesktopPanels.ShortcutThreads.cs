using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace HagoromoChan.Desktop;

internal sealed partial class DesktopPanels
{
    private const int ThreadShortcutAppCommand = 0x0319;
    private const int ThreadShortcutBack = 1;
    private const int ThreadShortcutForward = 2;
    private const int ThreadShortcutDeviceMask = 0xf000;
    private const int ThreadShortcutKeyModifiers = 0x000c;
    private readonly HashSet<Key> _claimedThreadShortcutKeys = [];

    internal void WireThreadShortcuts()
    {
        foreach (var window in new[] { _owner, Conversation })
        {
            window.PreviewKeyDown += OnThreadShortcutKeyDown;
            window.PreviewMouseUp += OnThreadShortcutMouseUp;
            window.PreviewKeyUp += (_, e) => _claimedThreadShortcutKeys.Remove(ThreadShortcutKey(e));
            window.Deactivated += (_, _) => _claimedThreadShortcutKeys.Clear();
            // Native app commands cover devices that deliver an app-command instead
            // of a routed key. The hook is local to SSP's two relevant windows.
            if (PresentationSource.FromVisual(window) is HwndSource existing)
                existing.AddHook(OnThreadShortcutAppCommand);
            else
                window.SourceInitialized += (_, _) =>
                {
                    if (PresentationSource.FromVisual(window) is HwndSource source)
                        source.AddHook(OnThreadShortcutAppCommand);
                };
        }
    }

    private void OnThreadShortcutMouseUp(object sender, MouseButtonEventArgs e)
    {
        // WPF can handle WM_XBUTTONUP itself, so a driver using native mouse
        // buttons need not produce WM_APPCOMMAND. Consume only a real SSP
        // navigation, and only at release; a press alone cannot navigate.
        if (TryThreadShortcutMouseRelease(e.ChangedButton, Keyboard.Modifiers, TryThreadShortcut))
            e.Handled = true;
    }

    private static bool TryThreadShortcutMouseRelease(MouseButton button, ModifierKeys modifiers, Func<int, bool> navigate)
    {
        if (modifiers != ModifierKeys.None) return false;
        return button switch
        {
            MouseButton.XButton1 => navigate(ThreadShortcutBack),
            MouseButton.XButton2 => navigate(ThreadShortcutForward),
            _ => false
        };
    }

    private static Key ThreadShortcutKey(KeyEventArgs e) => e.Key == Key.System ? e.SystemKey : e.Key;

    private void OnThreadShortcutKeyDown(object sender, KeyEventArgs e)
    {
        var key = ThreadShortcutKey(e);
        var direction = ThreadShortcutDirection(e);
        if (direction == 0) return;
        if (e.IsRepeat)
        {
            e.Handled = _claimedThreadShortcutKeys.Contains(key);
            return;
        }
        _claimedThreadShortcutKeys.Remove(key);
        if (!TryThreadShortcut(direction)) return;
        _claimedThreadShortcutKeys.Add(key);
        e.Handled = true;
    }

    private static int ThreadShortcutDirection(KeyEventArgs e) => (ThreadShortcutKey(e), e.KeyboardDevice.Modifiers) switch
        {
            (Key.BrowserBack, ModifierKeys.None) or (Key.Left, ModifierKeys.Alt) => ThreadShortcutBack,
            (Key.BrowserForward, ModifierKeys.None) or (Key.Right, ModifierKeys.Alt) => ThreadShortcutForward,
            _ => 0
        };

    private nint OnThreadShortcutAppCommand(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != ThreadShortcutAppCommand) return 0;
        var packed = unchecked((int)lParam.ToInt64());
        var direction = (packed >> 16) & ~ThreadShortcutDeviceMask & 0xffff;
        if (direction is not (ThreadShortcutBack or ThreadShortcutForward) ||
            (packed & ThreadShortcutKeyModifiers) != 0 ||
            Keyboard.Modifiers != ModifierKeys.None)
            return 0;
        var key = direction == ThreadShortcutBack ? Key.BrowserBack : Key.BrowserForward;
        if ((_claimedThreadShortcutKeys.Contains(key) && Keyboard.IsKeyDown(key)) ||
            TryThreadShortcut(direction))
        {
            handled = true;
            return 1;
        }
        return 0;
    }

    private bool TryThreadShortcut(int direction)
    {
        if (_closing || _composing || _composerDragActive || _composerIdleHolds != 0 ||
            DesktopShortcutBlocked?.Invoke() == true || Mouse.Captured is not null ||
            Mouse.LeftButton == MouseButtonState.Pressed ||
            Mouse.RightButton == MouseButtonState.Pressed ||
            Mouse.MiddleButton == MouseButtonState.Pressed ||
            !Conversation.IsVisible || !Conversation.IsEnabled ||
            PresentationSource.FromVisual(Conversation) is not HwndSource surface ||
            Keyboard.FocusedElement is TextBox { SelectionLength: > 0 } ||
            Keyboard.FocusedElement is RichTextBox { Selection.IsEmpty: false })
            return false;

        if (NativeDesktop.TryCursor() is not { } cursor ||
            ThreadShortcutWindowFromPoint(new(cursor.X, cursor.Y)) != surface.Handle)
            return false;

        var point = Conversation.PointFromScreen(new Point(cursor.X, cursor.Y));
        if (Conversation.InputHitTest(point) is not DependencyObject hit) return false;
        var composer = ComposerOpen && _composerBubble is { IsVisible: true } bubble &&
            IsThreadShortcutWithin(hit, bubble) &&
            !IsThreadShortcutControl(hit, bubble, _composerTitle) &&
            !IsThreadShortcutWithin(hit, _draftAttachmentList) &&
            !HasThreadShortcutSelection(hit, bubble);

        string? hoveredThread = null;
        var history = false;
        if (!composer && HistoryOpen)
        {
            foreach (var row in _renderedRows)
            {
                if (row.IsSummary)
                {
                    if (!_threadCards.TryGetValue(row.Id, out var card) ||
                        !IsLaidOutHistoryCard(card.Element) || !IsThreadShortcutWithin(hit, card.Element))
                        continue;
                }
                else
                {
                    if (!_liveHistory.TryGetValue(row.Id, out var card) ||
                        !IsLaidOutHistoryCard(card.Card) || !IsThreadShortcutWithin(hit, card.Card) ||
                        IsThreadShortcutControl(hit, card.Card, card.HeaderAction) ||
                        HasThreadShortcutSelection(hit, card.Card) ||
                        card.Content.Children.OfType<FrameworkElement>().Any(child =>
                            DockPanel.GetDock(child) == Dock.Bottom && IsThreadShortcutWithin(hit, child)))
                        continue;
                }
                history = true;
                hoveredThread = row.ThreadId;
                break;
            }
        }

        if (!composer && !history) return false;
        if (direction == ThreadShortcutBack)
        {
            if (_openedThread is null && !BookmarkViewOpen) return false;
            NavigateThreadTitle(null, showHistory: true);
            return true;
        }
        if (_openedThread is not null || BookmarkViewOpen) return false;
        var selected = composer ? ComposerShortcutThread() : ExistingShortcutThread(hoveredThread);
        if (selected is null) return false;
        using var observation = BeginUserPresentationChange();
        OpenThread(selected, showHistory: true);
        return _openedThread == selected;
    }

    private string? ComposerShortcutThread()
    {
        // A dimmed title still identifies the same thread as the title action.
        // A visible but no longer valid title must not open a different thread.
        if (_composerTitleText.Text.Length != 0)
            return ExistingShortcutThread(ComposerThreadLabelTarget);
        if (!HistoryOpen) return null;
        for (var i = _renderedRows.Length - 1; i >= 0; i--)
        {
            var row = _renderedRows[i];
            if (row.ThreadId is not null && IsLaidOutHistoryRow(row) &&
                ExistingShortcutThread(row.ThreadId) is { } thread)
                return thread;
        }
        return null;
    }

    private string? ExistingShortcutThread(string? candidate) =>
        candidate is not null && ContainsThread(candidate)
            ? candidate : null;

    private static bool IsThreadShortcutControl(DependencyObject hit, DependencyObject boundary, ButtonBase title)
    {
        for (DependencyObject? element = hit; element is not null && element != boundary;
             element = ThreadShortcutParent(element))
            if ((element is ButtonBase && element != title) ||
                element is Hyperlink or MenuItem or ScrollBar or Thumb)
                return true;
        return false;
    }

    private static bool HasThreadShortcutSelection(DependencyObject hit, DependencyObject boundary)
    {
        for (DependencyObject? element = hit; element is not null && element != boundary;
             element = ThreadShortcutParent(element))
            if (element is TextBox { SelectionLength: > 0 } or RichTextBox { Selection.IsEmpty: false })
                return true;
        return false;
    }

    private static bool IsThreadShortcutWithin(DependencyObject hit, DependencyObject parent)
    {
        for (DependencyObject? element = hit; element is not null; element = ThreadShortcutParent(element))
            if (element == parent) return true;
        return false;
    }

    private static DependencyObject? ThreadShortcutParent(DependencyObject element) => element switch
    {
        Visual or Visual3D => VisualTreeHelper.GetParent(element),
        FrameworkContentElement content => content.Parent ?? ContentOperations.GetParent(content),
        ContentElement content => ContentOperations.GetParent(content),
        _ => null
    };

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ThreadShortcutPoint(int x, int y)
    {
        public readonly int X = x;
        public readonly int Y = y;
    }

    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    private static extern nint ThreadShortcutWindowFromPoint(ThreadShortcutPoint point);
}
