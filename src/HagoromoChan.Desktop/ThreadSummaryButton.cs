using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HagoromoChan.Desktop;

// Summary cards already act as one button. Keep that action and its keyboard,
// arrow and excerpt behavior, while making a newly exposed timestamp passive.
internal sealed class ThreadSummaryButton(TextBlock? timestamp) : Button
{
    internal bool IsTimestampSource(DependencyObject? source)
    {
        if (timestamp is null) return false;
        // WPF may report a text content element rather than the TextBlock.
        for (var target = source; target is not null; target = target switch
            {
                Visual visual => VisualTreeHelper.GetParent(visual),
                FrameworkContentElement content => content.Parent,
                _ => null
            })
        {
            if (ReferenceEquals(target, timestamp)) return true;
            if (ReferenceEquals(target, this)) break;
        }
        return false;
    }

    private bool IsTimestampPoint(MouseButtonEventArgs e)
    {
        if (timestamp is not { IsVisible: true }) return false;
        // ButtonBase captures the mouse after a press elsewhere in the card;
        // the release's OriginalSource may then be the button itself.
        var point = e.GetPosition(timestamp);
        return point.X >= 0 && point.X < timestamp.ActualWidth &&
            point.Y >= 0 && point.Y < timestamp.ActualHeight;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (IsTimestampSource(e.OriginalSource as DependencyObject) || (IsMouseCaptured && IsTimestampPoint(e)))
        {
            e.Handled = true;
            return; // do not let ButtonBase arm, focus or capture a date press
        }
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (IsTimestampSource(e.OriginalSource as DependencyObject) || (IsMouseCaptured && IsTimestampPoint(e)))
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
            e.Handled = true;
            return; // dragging from a title into the date cannot activate it
        }
        base.OnMouseLeftButtonUp(e);
    }
}
