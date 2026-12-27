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
    internal sealed record Target(DockPanel Bubble, DockPanel Header, Func<bool> IsOffered, Func<bool> CanBookmark,
        Func<object?, bool> OrdinaryExcluded, Action Activate, Action Bookmark);

    internal enum Region { Excluded, Ordinary, BookmarkOnly, BookmarkAndOrdinary }

    private sealed record Pressed(Target Target, Region Region, Point Start, long Started, bool Second);
    private sealed record Pending(Target Target, Region Region, long Started);
    private Pressed? _pressed;
    private Pending? _pending;
    private readonly DispatcherTimer _timer;

    internal HistoryCardClickTracker()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background);
        _timer.Tick += (_, _) => FlushSingle();
    }

    internal static Region Classify(Target target, object? source)
    {
        var original = source as DependencyObject;
        var inHeader = false;
        var selectable = false;
        for (var child = original; child is not null; child = Parent(child))
        {
            if (child is ButtonBase or Hyperlink) return Region.Excluded;
            if (child is TextBoxBase or ScrollBar or Thumb) selectable = true;
            if (child == target.Header) inHeader = true;
            if (child != target.Bubble) continue;
            if (target.CanBookmark() && !selectable)
            {
                if (inHeader) return Region.BookmarkOnly;
                // These are actual paper/frame/tail hit surfaces, not the
                // selectable TextBox/RichTextBox viewport or attachment rows.
                if (original == target.Bubble || target.Bubble.Children.Cast<UIElement>().Any(element => element == original))
                    return Region.BookmarkAndOrdinary;
            }
            return target.OrdinaryExcluded(source) ? Region.Excluded : Region.Ordinary;
        }
        return Region.Excluded;
    }

    private static DependencyObject? Parent(DependencyObject child) =>
        child is Visual ? VisualTreeHelper.GetParent(child) :
        child is FrameworkContentElement content ? content.Parent : null;

    private static bool Eligible(Region region) =>
        region is Region.BookmarkOnly or Region.BookmarkAndOrdinary;

    private static bool Near(Point a, Point b) =>
        Math.Abs(a.X - b.X) < SystemParameters.MinimumHorizontalDragDistance &&
        Math.Abs(a.Y - b.Y) < SystemParameters.MinimumVerticalDragDistance;

    // WPF supplies the OS double-click count (time and pointer distance).
    // Our own first release must also be from the same eligible surface.
    internal bool ContinuesPending(object? source, MouseButton button, int clickCount, ModifierKeys modifiers) =>
        _pending is { } pending && button == MouseButton.Left && clickCount == 2 && modifiers == ModifierKeys.None &&
        pending.Target.IsOffered() && Classify(pending.Target, source) == pending.Region;

    internal void Press(Target target, object? source, Point position, int clickCount, ModifierKeys modifiers)
    {
        var region = Classify(target, source);
        var second = _pending is { } pending && ReferenceEquals(pending.Target, target) &&
            ContinuesPending(source, MouseButton.Left, clickCount, modifiers);
        Cancel();
        if (!target.IsOffered()) return;
        if (second)
        {
            _pressed = new(target, region, position, TimeProvider.System.GetTimestamp(), true);
            return;
        }
        // Third and subsequent clicks never trigger another bookmark. A
        // modified first click keeps its pre-existing ordinary behavior.
        if (clickCount != 1) return;
        if (modifiers != ModifierKeys.None)
            region = region == Region.BookmarkAndOrdinary ? Region.Ordinary :
                region == Region.BookmarkOnly ? Region.Excluded : region;
        if (region != Region.Excluded)
            _pressed = new(target, region, position, TimeProvider.System.GetTimestamp(), false);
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
            !new Rect(target.Bubble.RenderSize).Contains(position) || !Near(press.Start, position)) return;
        if (press.Region == Region.Ordinary)
        {
            // Original click activation remains immediate; an ordinary text
            // selection or control never owns a bookmark click lease.
            if (!target.OrdinaryExcluded(source)) target.Activate();
            return;
        }
        if (modifiers != ModifierKeys.None || Classify(target, source) != press.Region) return;
        if (press.Second)
        {
            target.Bookmark();
            return;
        }
        _pending = new(target, press.Region, press.Started);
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
        if (pending is { Region: Region.BookmarkAndOrdinary } && pending.Target.IsOffered())
            pending.Target.Activate();
    }

    internal void Cancel()
    {
        _timer.Stop();
        _pending = null;
        _pressed = null;
    }
}
