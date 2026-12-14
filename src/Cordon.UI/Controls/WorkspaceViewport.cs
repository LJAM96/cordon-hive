using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Cordon.UI.Controls;

/// <summary>Keeps a list or tab body bounded while allowing the page to scroll past tall toolbars.</summary>
public sealed class WorkspaceViewport : Panel
{
    private ScrollViewer? _scroller;
    public double MinimumBodyHeight { get; set; } = 320;
    public double CompactBodyHeight { get; set; } = 320;
    public double CompactWidth { get; set; } = 800;

    public WorkspaceViewport()
    {
        Loaded += (_, _) =>
        {
            for (var parent = VisualTreeHelper.GetParent(this); parent != null; parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is not ScrollViewer scroller)
                    continue;
                _scroller = scroller;
                scroller.SizeChanged += OnViewportChanged;
                InvalidateMeasure();
                break;
            }
        };
        Unloaded += (_, _) =>
        {
            if (_scroller != null)
                _scroller.SizeChanged -= OnViewportChanged;
            _scroller = null;
        };
    }

    private void OnViewportChanged(object sender, SizeChangedEventArgs args) => InvalidateMeasure();

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.FirstOrDefault() is not Grid grid)
            return default;

        var heights = new double[grid.RowDefinitions.Count];
        foreach (FrameworkElement child in grid.Children)
        {
            var row = Grid.GetRow(child);
            if (grid.RowDefinitions[row].Height.IsAuto && child.Visibility == Visibility.Visible)
            {
                child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
                heights[row] = Math.Max(heights[row], child.DesiredSize.Height);
            }
        }

        var body = availableSize.Width < CompactWidth ? CompactBodyHeight : MinimumBodyHeight;
        var height = Math.Max(_scroller?.ActualHeight ?? 0,
            body + heights.Sum() + grid.RowSpacing * (heights.Length - 1) + grid.Padding.Top + grid.Padding.Bottom);
        grid.Measure(new Size(availableSize.Width, height));
        return new Size(grid.DesiredSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Children[0].Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));
        return finalSize;
    }
}

