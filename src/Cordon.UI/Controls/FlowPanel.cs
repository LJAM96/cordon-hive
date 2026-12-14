using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Cordon.UI.Controls;

/// <summary>Wraps commands at their natural width, or lays out equal-width cards and fields.</summary>
public sealed class FlowPanel : Panel
{
    public double MinimumItemWidth { get; set; }
    public int MaximumColumns { get; set; } = int.MaxValue;
    public double Spacing { get; set; } = 8;
    public bool FillHeight { get; set; }

    protected override Size MeasureOverride(Size availableSize) => Layout(availableSize, false);

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize, true);
        return finalSize;
    }

    private Size Layout(Size available, bool arrange)
    {
        var items = Children.Where(child => child.Visibility == Visibility.Visible).ToArray();
        if (items.Length == 0)
            return new Size(0, 0);

        var width = available.Width;
        var uniform = MinimumItemWidth > 0 && double.IsFinite(width);
        var columns = Math.Clamp(MaximumColumns, 1, items.Length);
        if (uniform)
            columns = Math.Clamp((int)((width + Spacing) / (MinimumItemWidth + Spacing)), 1, columns);

        var cellWidth = uniform ? Math.Max(0, (width - (columns - 1) * Spacing) / columns) : width;
        var rows = (items.Length + columns - 1) / columns;
        var fixedHeight = FillHeight && uniform && double.IsFinite(available.Height);
        var cellHeight = fixedHeight ? Math.Max(0, (available.Height - (rows - 1) * Spacing) / rows) : double.PositiveInfinity;
        double x = 0, y = 0, rowHeight = 0, usedWidth = 0;
        int inRow = 0;
        foreach (var item in items)
        {
            if (!arrange)
                item.Measure(new Size(cellWidth, cellHeight));
            var itemWidth = uniform ? cellWidth : Math.Min(width, item.DesiredSize.Width);
            var itemHeight = fixedHeight ? cellHeight : item.DesiredSize.Height;
            if (inRow > 0 && (inRow == columns || (!uniform && x + itemWidth > width)))
            {
                y += rowHeight + Spacing;
                x = 0;
                rowHeight = 0;
                inRow = 0;
            }
            if (arrange)
                item.Arrange(new Rect(x, y, itemWidth, itemHeight));
            usedWidth = Math.Max(usedWidth, x + itemWidth);
            x += itemWidth + Spacing;
            rowHeight = Math.Max(rowHeight, itemHeight);
            inRow++;
        }
        return new Size(usedWidth, y + rowHeight);
    }
}
