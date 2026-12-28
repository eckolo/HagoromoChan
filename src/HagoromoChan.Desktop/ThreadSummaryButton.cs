using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HagoromoChan.Desktop;

// Summary rows have no inner actions. Treat their entire paper surface as
// one button while rejecting a drag, modified click or trailing OS click.
// The inherited keyboard/automation button action remains available.
internal sealed class ThreadSummaryButton : Button
{
    private Point? _press;

    internal void BindSurface(Border surface)
    {
        surface.PreviewMouseLeftButtonDown += (_, e) =>
            PreviewPress(e, e.GetPosition(surface), e.ClickCount, Keyboard.Modifiers);
        surface.PreviewMouseMove += (_, e) =>
        {
            MovePointer(e.GetPosition(surface), e.LeftButton == MouseButtonState.Pressed);
        };
        surface.MouseLeave += (_, _) => CancelPointer();
        surface.PreviewMouseWheel += (_, _) => CancelPointer();
        surface.IsVisibleChanged += (_, _) => CancelPointer();
        surface.PreviewMouseDown += (_, e) => { if (e.ChangedButton != MouseButton.Left) CancelPointer(); };
        surface.PreviewMouseLeftButtonUp += (_, e) =>
            PreviewRelease(e, e.GetPosition(surface), surface.RenderSize, Keyboard.Modifiers);
    }

    internal void PreviewPress(MouseButtonEventArgs e, Point point, int count, ModifierKeys modifiers)
    {
        e.Handled = true;
        BeginPointer(point, count, modifiers);
    }

    internal void PreviewRelease(MouseButtonEventArgs e, Point point, Size surface, ModifierKeys modifiers)
    {
        e.Handled = true;
        FinishPointer(point, surface, modifiers);
    }

    internal void BeginPointer(Point point, int count, ModifierKeys modifiers)
    {
        _press = count == 1 && modifiers == ModifierKeys.None && IsEnabled ? point : null;
    }

    private static bool Near(Point a, Point b) =>
        Math.Abs(a.X - b.X) < SystemParameters.MinimumHorizontalDragDistance &&
        Math.Abs(a.Y - b.Y) < SystemParameters.MinimumVerticalDragDistance;

    internal void MovePointer(Point point, bool leftPressed)
    {
        if (_press is { } start && (!leftPressed || !Near(start, point))) CancelPointer();
    }

    internal void CancelPointer() => _press = null;

    internal void FinishPointer(Point point, Size surface, ModifierKeys modifiers)
    {
        var start = _press;
        CancelPointer();
        if (start is { } pressed && modifiers == ModifierKeys.None && IsEnabled &&
            new Rect(surface).Contains(point) && Near(pressed, point))
            OnClick();
    }
}
