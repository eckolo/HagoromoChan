using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace HagoromoChan.Desktop;

// Normal WPF parent layout only: retained TextBoxes are measured at one finite
// constraint in each pass, and are arranged into the same budget. No body is
// pre-arranged full-height or manually translated behind a second viewport.
internal sealed class NativeConversationLayout : Panel
{
    private double _budget;
    private double _composerHeight;
    private double _navigationHeight;
    private double _historyHeight;
    private double _hintHeight;
    private bool _showHintWithHistory;
    public void SetShowHintWithHistory(bool show)
    {
        if (_showHintWithHistory == show) return;
        _showHintWithHistory = show;
        InvalidateMeasure();
    }
    public NativeHistoryStack? History { get; set; }
    public FrameworkElement? Hint { get; set; }
    public FrameworkElement? Navigation { get; set; }
    public FrameworkElement? Composer { get; set; }
    public FrameworkElement? HistoryOverlay { get; set; }
    internal const double HistoryOverlayWidth = 6;
    private double _minimumComposerHeight;
    private double _workAreaHistoryBudget;

    public void SetWorkAreaHistoryBudget(double budget)
    {
        if (_workAreaHistoryBudget == budget) return;
        _workAreaHistoryBudget = budget;
        InvalidateMeasure();
    }

    public void SetMinimumComposerHeight(double height)
    {
        if (_minimumComposerHeight == height) return;
        _minimumComposerHeight = height;
        InvalidateMeasure();
    }

    public void SetClientBudget(double width, double height)
    {
        if (Width == width && _budget == height) return;
        Width = width;
        MaxHeight = _budget = height;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = Math.Min(Width, availableSize.Width);
        var budget = Math.Min(_budget, availableSize.Height);
        if (!double.IsFinite(width) || !double.IsFinite(budget)) return default;

        static double Measure(UIElement? child, double width, double height)
        {
            if (child is null || child.Visibility == Visibility.Collapsed) return 0;
            child.Measure(new Size(width, height));
            return Math.Min(height, child.DesiredSize.Height);
        }

        // Reserve the navigation bar and let the draft take its natural
        // height within the finite editor cap before offering history space.
        _navigationHeight = Measure(Navigation, width, budget);
        _composerHeight = Measure(Composer, width, budget - _navigationHeight);
        var historyBudget = budget - _navigationHeight - _composerHeight;
        // A scoped history-gap notice remains visible alongside cached cards.
        // Measure it before history, not as the empty-history fallback.
        _hintHeight = _showHintWithHistory ? Measure(Hint, width, historyBudget) : 0;
        historyBudget -= _hintHeight;
        History?.SetHeightProbeLimit(Math.Max(budget - _navigationHeight - _hintHeight, _workAreaHistoryBudget));
        _historyHeight = Measure(History, width, historyBudget);
        // Keep the editor usable, but give its extra room to the last card
        // when the card would otherwise scroll despite fitting alongside it.
        if (History is { } stack && stack.BottomShortage > 0 &&
            _composerHeight > _minimumComposerHeight && _minimumComposerHeight > 0)
        {
            var amount = Math.Min(stack.BottomShortage, _composerHeight - _minimumComposerHeight);
            _composerHeight = Measure(Composer, width, _composerHeight - amount);
            historyBudget = budget - _navigationHeight - _composerHeight - _hintHeight;
            _historyHeight = Measure(History, width, historyBudget);
        }
        if (!_showHintWithHistory)
            _hintHeight = _historyHeight == 0 ? Measure(Hint, width, historyBudget) : 0;
        // Overlay is measured independently; it never participates in budgets.
        HistoryOverlay?.Measure(new Size(HistoryOverlayWidth, _historyHeight));
        return new Size(width, _historyHeight + _hintHeight + _composerHeight + _navigationHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var y = 0.0;
        void Place(UIElement? child, double height)
        {
            if (child is null || child.Visibility == Visibility.Collapsed) return;
            var h = Math.Max(0, Math.Min(height, finalSize.Height - y));
            child.Arrange(new Rect(0, y, finalSize.Width, h));
            y += h;
        }

        Place(History, _historyHeight);
        if (Hint is { } hint) hint.Opacity = _hintHeight > 0 ? 1 : 0;
        Place(Hint, _hintHeight);
        Place(Composer, _composerHeight);
        Place(Navigation, _navigationHeight);
        if (HistoryOverlay is { } overlay)
        {
            var height = Math.Min(_historyHeight, finalSize.Height);
            var left = Math.Max(0, finalSize.Width - HistoryOverlayWidth);
            overlay.Arrange(new Rect(left, 0, Math.Min(HistoryOverlayWidth, finalSize.Width), height));
            // The guaranteed outer margin is 7 DIP even on summaries. An
            // actual right-pointing tail can occupy that lane: exclude its
            // rectangle from both painting and hit testing, preserving clicks.
            Geometry clip = new RectangleGeometry(new Rect(0, 0, HistoryOverlayWidth, height));
            if (History is { } history)
                foreach (var card in history.Children.OfType<DockPanel>().Where(history.Offers))
                    if (card.Children.Count > 0 && card.Children[0] is System.Windows.Shapes.Polygon tail && tail.Visibility == Visibility.Visible)
                    {
                        var origin = tail.TranslatePoint(new Point(0, 0), this);
                        var rect = new Rect(origin.X - left, origin.Y, tail.ActualWidth, tail.ActualHeight);
                        if (rect.IntersectsWith(new Rect(0, 0, HistoryOverlayWidth, height)))
                            clip = new CombinedGeometry(GeometryCombineMode.Exclude, clip, new RectangleGeometry(rect));
                    }
            overlay.Clip = clip;
        }
        return finalSize;
    }
}

internal sealed class NativeHistoryStack : Panel
{
    private readonly List<(UIElement Card, double Height)> _slots = [];
    private readonly HashSet<UIElement> _offered = [];
    private double _minimumCardHeight;
    private bool _pinFirst;
    private int _expandedCardIndex = -1;
    public double BottomShortage { get; private set; }
    private double _heightProbeLimit;

    public void SetHeightProbeLimit(double height)
    {
        if (_heightProbeLimit == height) return;
        _heightProbeLimit = height;
        InvalidateMeasure();
    }

    public void SetPinFirst(bool pinFirst)
    {
        if (_pinFirst == pinFirst) return;
        _pinFirst = pinFirst;
        InvalidateMeasure();
    }
    private readonly Dictionary<UIElement, double> _previewMinimums = [];
    public void SetPreviewMinimums(Dictionary<UIElement, double> previewMinimums)
    {
        if (_previewMinimums.Count == previewMinimums.Count &&
            previewMinimums.All(pair => _previewMinimums.TryGetValue(pair.Key, out var height) && height == pair.Value))
            return;
        _previewMinimums.Clear();
        foreach (var (card, height) in previewMinimums) _previewMinimums.Add(card, height);
        InvalidateMeasure();
    }

    public void SetExpandedCardIndex(int index)
    {
        if (_expandedCardIndex == index) return;
        _expandedCardIndex = index;
        InvalidateMeasure();
    }

    public bool Offers(UIElement element) => _offered.Contains(element);

    public void SetMinimumCardHeight(double height)
    {
        if (_minimumCardHeight == height) return;
        _minimumCardHeight = height;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _slots.Clear();
        BottomShortage = 0;
        if (!double.IsFinite(availableSize.Width) || !double.IsFinite(availableSize.Height)) return default;
        var budget = availableSize.Height;
        var remaining = budget;
        // The projection selects the contiguous candidate range; the
        // live layout alone decides which full cards fit and get offered.
        // An explicit reveal/navigation anchor is the sole leading exception.
        var count = InternalChildren.Count;
        var measureHeight = Math.Max(budget, _heightProbeLimit);
        bool AddCard(int index)
        {
            var card = InternalChildren[index];
            var minimum = Math.Max(_minimumCardHeight, _previewMinimums.GetValueOrDefault(card));
            if (remaining < minimum && _slots.Count > 0) return false;
            if (measureHeight < minimum) return false;

            // Measure the real card before applying its final height cap.
            card.Measure(new Size(availableSize.Width, measureHeight));
            var full = card.DesiredSize.Height;
            if (_slots.Count == 0)
                BottomShortage = Math.Max(0, Math.Max(full, minimum) - budget);
            if (remaining < minimum || (full > remaining && _slots.Count > 0)) return false;

            var slot = Math.Min(full, remaining);
            if (slot <= 0) return false;
            card.Measure(new Size(availableSize.Width, slot));
            _slots.Add((card, slot));
            remaining -= slot;
            return true;
        }

        if (_expandedCardIndex >= 0 && _expandedCardIndex < count)
        {
            // Keep the card clicked by the user in the offered range even
            // when its expanded height pushes later cards out. Add what fits
            // above it, then below it, without changing the displayed order.
            if (AddCard(_expandedCardIndex))
            {
                for (var i = _expandedCardIndex - 1; i >= 0 && AddCard(i); i--) { }
                _slots.Reverse();
                for (var i = _expandedCardIndex + 1; i < count && AddCard(i); i++) { }
            }
        }
        else
        {
            for (var offset = 0; offset < count; offset++)
                if (!AddCard(_pinFirst ? offset : count - 1 - offset)) break;
            if (!_pinFirst) _slots.Reverse();
        }
        return new Size(availableSize.Width, budget - remaining);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var y = 0.0;
        _offered.Clear();
        foreach (var (card, height) in _slots)
        {
            if (y + height > finalSize.Height) break;
            _offered.Add(card);
            y += height;
        }

        // Keep candidates measurable for the next pass. Hidden, unlike
        // Collapsed, reserves their measured size but removes them from the
        // visible surface even if WPF still has their last arrange rectangle.
        // A clip alone waits for the excluded child to be arranged again.
        foreach (UIElement card in InternalChildren)
            if (!_offered.Contains(card))
            {
                card.IsHitTestVisible = false;
                card.Visibility = Visibility.Hidden;
            }

        y = 0.0;
        foreach (var (card, height) in _slots)
        {
            if (!_offered.Contains(card)) break;
            card.Visibility = Visibility.Visible;
            card.Arrange(new Rect(0, y, finalSize.Width, height));
            card.IsHitTestVisible = true;
            y += height;
        }
        return finalSize;
    }
}
