using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace HagoromoChan.Desktop;

// One tracker per conversation, not per message. A pending first click cannot
// be completed in another card, after navigation, or by a retired visual.
internal sealed class HistoryCardClickTracker
{
    internal sealed record Target(DockPanel Bubble, DockPanel Header, Button Title, Func<string?> GroupedThread, Func<bool> IsOffered, Func<bool> CanBookmark,
        Func<object?, bool> OrdinaryExcluded, Action<long> Activate, Action Bookmark);

    internal enum Region { Excluded, Ordinary, BookmarkOnly, BookmarkAndOrdinary, BookmarkText }

    private sealed record Pressed(Target Target, Region Region, Point Start, long Started, bool Second, string? Thread);
    private sealed record Pending(Target Target, Region Region, long Started, string? Thread, long InputAt);
    private Pressed? _pressed;
    private Pending? _pending;
    private readonly DispatcherTimer _timer;

    internal HistoryCardClickTracker()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background);
        _timer.Tick += (_, _) => FlushSingle();
    }

    internal static Region Classify(Target target, object? source, Point? position = null)
    {
        var original = source as DependencyObject;
        var grouped = target.GroupedThread() is not null;
        var inHeader = false;
        TextBoxBase? textBody = null;
        var scrolling = false;
        for (var child = original; child is not null; child = Parent(child))
        {
            if (child is Hyperlink || child is ButtonBase && !(grouped && ReferenceEquals(child, target.Title))) return Region.Excluded;
            if (child is ScrollBar or Thumb) scrolling = true;
            if (child is TextBoxBase body) textBody = body;
            if (child == target.Header) inHeader = true;
            if (child != target.Bubble) continue;
            if (grouped && scrolling) return Region.Excluded;
            if (textBody is RichTextBox rich && position is { } point &&
                IsRichLinkAt(rich, target.Bubble.TranslatePoint(point, rich))) return Region.Excluded;
            if (target.CanBookmark() && !scrolling)
            {
                if (inHeader) return grouped ? Region.BookmarkAndOrdinary : Region.BookmarkOnly;
                if (textBody is not null)
                {
                    return Region.BookmarkText;
                }
                // These are actual paper/frame/tail hit surfaces, not the
                // selectable TextBox/RichTextBox viewport or attachment rows.
                if (original == target.Bubble || target.Bubble.Children.Cast<UIElement>().Any(element => element == original))
                    return Region.BookmarkAndOrdinary;
            }
            return grouped || !target.OrdinaryExcluded(source) ? Region.Ordinary : Region.Excluded;
        }
        return Region.Excluded;
    }

    private static bool IsRichLinkAt(RichTextBox rich, Point point)
    {
        var pointer = rich.GetPositionFromPoint(point, snapToText: false);
        for (var child = pointer?.Parent as DependencyObject; child is not null; child = Parent(child))
        {
            if (child is Hyperlink) return true;
            if (child == rich.Document) break;
        }
        return false;
    }

    private static DependencyObject? Parent(DependencyObject child) =>
        child is Visual ? VisualTreeHelper.GetParent(child) :
        child is FrameworkContentElement content ? content.Parent : null;

    private static bool Near(Point a, Point b) =>
        Math.Abs(a.X - b.X) < SystemParameters.MinimumHorizontalDragDistance &&
        Math.Abs(a.Y - b.Y) < SystemParameters.MinimumVerticalDragDistance;

    // WPF supplies the OS double-click count (time and pointer distance).
    // Our own first release must also be from the same eligible surface.
    internal bool ContinuesPending(object? source, MouseButton button, int clickCount, ModifierKeys modifiers, Func<IInputElement, Point>? getPosition = null) =>
        _pending is { } pending && button == MouseButton.Left && clickCount == 2 && modifiers == ModifierKeys.None &&
        pending.Target.IsOffered() && pending.Thread == pending.Target.GroupedThread() && Classify(pending.Target, source, getPosition?.Invoke(pending.Target.Bubble)) == pending.Region;

    internal bool Press(Target target, object? source, Point position, int clickCount, ModifierKeys modifiers)
    {
        var region = Classify(target, source, position);
        var thread = target.GroupedThread();
        var second = _pending is { } pending && ReferenceEquals(pending.Target, target) &&
            ContinuesPending(source, MouseButton.Left, clickCount, modifiers, _ => position);
        Cancel();
        if (!target.IsOffered()) return false;
        if (second)
        {
            _pressed = new(target, region, position, TimeProvider.System.GetTimestamp(), true, thread);
            return region == Region.BookmarkText;
        }
        // Third and subsequent clicks never trigger another bookmark. A
        // modified first click keeps its pre-existing ordinary behavior.
        if (clickCount != 1) return clickCount > 2 && modifiers == ModifierKeys.None && region == Region.BookmarkText;
        if (modifiers != ModifierKeys.None && thread is not null) return false;
        if (modifiers != ModifierKeys.None)
            region = region is Region.BookmarkAndOrdinary or Region.BookmarkText ? Region.Ordinary :
                region == Region.BookmarkOnly ? Region.Excluded : region;
        if (region != Region.Excluded)
            _pressed = new(target, region, position, TimeProvider.System.GetTimestamp(), false, thread);
        return false;
    }

    // Called before the selectable TextBox/RichTextBox receives its second
    // down. The first press is not handled: normal caret and drag selection
    // remain native. Modifier-clicks retain native word/selection behavior.
    internal void PreviewPress(Target target, MouseButtonEventArgs e, object? source,
        Point position, int clickCount, ModifierKeys modifiers)
    {
        var title = false;
        if (target.GroupedThread() is not null)
            for (var child = source as DependencyObject; child is not null && child != target.Bubble; child = Parent(child))
                if (ReferenceEquals(child, target.Title)) { title = true; break; }
        // The grouped title's pointer click shares the same delayed lease as
        // its surrounding header; keep its existing keyboard Button action.
        if (Press(target, source, position, clickCount, modifiers) || title) e.Handled = true;
    }

    internal void Move(Target target, Point position, bool leftPressed)
    {
        if (_pressed is { } press && ReferenceEquals(press.Target, target) &&
            (!leftPressed || !Near(press.Start, position))) _pressed = null;
    }

    internal void Leave(Target target)
    {
        if (_pressed is { } press && ReferenceEquals(press.Target, target)) _pressed = null;
    }

    internal void Release(Target target, object? source, Point position, ModifierKeys modifiers)
    {
        var press = _pressed;
        _pressed = null;
        if (press is null || !ReferenceEquals(press.Target, target) || !target.IsOffered() ||
            !new Rect(target.Bubble.RenderSize).Contains(position) || !Near(press.Start, position) ||
            press.Thread != target.GroupedThread() || press.Thread is not null && modifiers != ModifierKeys.None) return;
        if (press.Region == Region.Ordinary)
        {
            // Original click activation remains immediate; an ordinary text
            // selection or control never owns a bookmark click lease.
            if (press.Thread is not null ? Classify(target, source, position) != Region.Excluded : !target.OrdinaryExcluded(source))
                target.Activate(Environment.TickCount64);
            return;
        }
        if (modifiers != ModifierKeys.None || Classify(target, source, position) != press.Region) return;
        if (press.Second)
        {
            target.Bookmark();
            return;
        }
        _pending = new(target, press.Region, press.Started, press.Thread, Environment.TickCount64);
        var remaining = NativeDesktop.DoubleClickInterval - TimeProvider.System.GetElapsedTime(press.Started);
        if (remaining <= TimeSpan.Zero)
        {
            FlushSingle();
            return;
        }
        _timer.Interval = remaining;
        _timer.Start();
    }

    internal void FlushSingle()
    {
        _timer.Stop();
        var pending = _pending;
        _pending = null;
        if (pending is { Region: Region.BookmarkAndOrdinary or Region.BookmarkText } && pending.Target.IsOffered() && pending.Thread == pending.Target.GroupedThread())
            pending.Target.Activate(pending.InputAt);
    }

    internal void Cancel()
    {
        _timer.Stop();
        _pending = null;
        _pressed = null;
    }
}
