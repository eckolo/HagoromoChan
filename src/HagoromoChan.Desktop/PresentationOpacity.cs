using System.Windows;

namespace HagoromoChan.Desktop;

// Change only the element chosen by the caller. Visibility, input and
// timing belong to the calling presentation, not this visual operation.
internal static class PresentationOpacity
{
    public static void SetDimmed(UIElement element, bool dimmed, double dimOpacity) =>
        element.SetCurrentValue(UIElement.OpacityProperty, dimmed ? dimOpacity : 1d);
}
