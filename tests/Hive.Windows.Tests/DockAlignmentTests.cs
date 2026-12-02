using Cordon.Shared.Windows;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class DockAlignmentTests
{
    private static readonly MonitorWorkArea Monitor = new(
        new PixelRect(0, 0, 1920, 1080),
        new PixelRect(0, 0, 1920, 1032),
        DpiScale: 1.0);

    private static readonly PixelRect BottomTaskbar = new(0, 1032, 1920, 48);

    [Fact]
    public void StartAlignment_PlacesOverlayAtLeftEndOfBottomTaskbar()
    {
        var result = DockGeometryCalculator.ComputeOverlayPlacement(
            Monitor, BottomTaskbar, TaskbarEdge.Bottom, 40, 40, isAutoHide: false,
            alignment: DockAlignment.Start);

        Assert.True(result.PlacedInsideTaskbar);
        Assert.Equal(4, result.OverlayBounds.X);
        Assert.True(BottomTaskbar.Contains(result.OverlayBounds));
    }

    [Fact]
    public void DefaultAlignment_StillPlacesOverlayAtRightEnd()
    {
        var result = DockGeometryCalculator.ComputeOverlayPlacement(
            Monitor, BottomTaskbar, TaskbarEdge.Bottom, 40, 40, isAutoHide: false);

        Assert.True(result.PlacedInsideTaskbar);
        Assert.Equal(1920 - 40 - 4, result.OverlayBounds.X);
    }

    [Fact]
    public void StartAlignment_SkipsReservedRegionAtLeft()
    {
        var reserved = new[] { new PixelRect(0, 1032, 200, 48) };

        var result = DockGeometryCalculator.ComputeOverlayPlacement(
            Monitor, BottomTaskbar, TaskbarEdge.Bottom, 40, 40, isAutoHide: false,
            reservedRegions: reserved, alignment: DockAlignment.Start);

        Assert.True(result.PlacedInsideTaskbar);
        Assert.Equal(204, result.OverlayBounds.X);
    }

    [Fact]
    public void StartAlignment_AutoHideTaskbar_PlacesAtBottomLeftOfWorkArea()
    {
        var fullWorkArea = new MonitorWorkArea(
            new PixelRect(0, 0, 1920, 1080),
            new PixelRect(0, 0, 1920, 1080),
            DpiScale: 1.0);

        var result = DockGeometryCalculator.ComputeOverlayPlacement(
            fullWorkArea, BottomTaskbar, TaskbarEdge.Bottom, 40, 40, isAutoHide: true,
            alignment: DockAlignment.Start);

        Assert.False(result.PlacedInsideTaskbar);
        Assert.Equal(4, result.OverlayBounds.X);
        Assert.Equal(1080 - 40 - 4, result.OverlayBounds.Y);
    }

    [Fact]
    public void Controller_PassesPreferredAlignmentThrough()
    {
        var controller = new ExperimentalTaskbarDockController { PreferredAlignment = DockAlignment.Start };
        var snapshot = new TaskbarSnapshot(Monitor, BottomTaskbar, TaskbarEdge.Bottom, IsAutoHide: false);

        var decision = controller.Evaluate(snapshot, 40, 40, isFullscreenAppActive: false);

        Assert.Equal(4, decision.Bounds.X);
    }
}
