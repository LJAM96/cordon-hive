using Cordon.Shared.Windows;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class LaboratoryMapWindowsTests
{
    [Theory]
    [InlineData(0.0, 0.0, 1200.0, 800.0)]
    [InlineData(0.25, 0.75, 1200.0, 800.0)]
    [InlineData(0.5, 0.5, 1920.0, 1080.0)]
    [InlineData(1.0, 1.0, 1200.0, 800.0)]
    public void NormalizedAndCanvasConversions_RoundTripAccurately(
        double normX,
        double normY,
        double width,
        double height)
    {
        var (canvasX, canvasY) = LaboratoryMapGeometry.NormalizedToCanvas(normX, normY, width, height);
        var (roundTripX, roundTripY) = LaboratoryMapGeometry.CanvasToNormalized(canvasX, canvasY, width, height);

        Assert.Equal(normX, roundTripX, precision: 6);
        Assert.Equal(normY, roundTripY, precision: 6);
    }

    [Fact]
    public void NormalizedAndCanvasConversions_ClampOutOfBoundsAndGuardInvalidInputs()
    {
        var (clampedCanvasX, clampedCanvasY) = LaboratoryMapGeometry.NormalizedToCanvas(-0.25, 1.4, 1000.0, 500.0);
        Assert.Equal(0.0, clampedCanvasX, precision: 6);
        Assert.Equal(500.0, clampedCanvasY, precision: 6);

        var (clampedNormX, clampedNormY) = LaboratoryMapGeometry.CanvasToNormalized(-40.0, 650.0, 1000.0, 500.0);
        Assert.Equal(0.0, clampedNormX, precision: 6);
        Assert.Equal(1.0, clampedNormY, precision: 6);

        Assert.Equal((0.0, 0.0), LaboratoryMapGeometry.NormalizedToCanvas(0.5, 0.5, 0.0, 500.0));
        Assert.Equal((0.0, 0.0), LaboratoryMapGeometry.NormalizedToCanvas(0.5, 0.5, 1000.0, -10.0));
        Assert.Equal((0.0, 0.0), LaboratoryMapGeometry.CanvasToNormalized(100.0, 100.0, -5.0, 500.0));
        Assert.Equal((0.0, 0.0), LaboratoryMapGeometry.CanvasToNormalized(100.0, 100.0, 1000.0, double.NaN));

        var (nanCanvasX, nanCanvasY) = LaboratoryMapGeometry.NormalizedToCanvas(double.NaN, double.PositiveInfinity, 1000.0, 500.0);
        Assert.Equal(0.0, nanCanvasX, precision: 6);
        Assert.Equal(0.0, nanCanvasY, precision: 6);

        var (infNormX, infNormY) = LaboratoryMapGeometry.CanvasToNormalized(double.PositiveInfinity, double.NaN, 1000.0, 500.0);
        Assert.Equal(0.0, infNormX, precision: 6);
        Assert.Equal(0.0, infNormY, precision: 6);
    }

    [Theory]
    [InlineData(0.113, 0.244, 1000.0, 1000.0, 20, 0.12, 0.24)]
    [InlineData(0.113, 0.244, 1000.0, 1000.0, 25, 0.125, 0.25)]
    [InlineData(0.51, 0.49, 800.0, 400.0, 50, 0.5, 0.5)]
    [InlineData(0.99, 0.99, 1000.0, 1000.0, 200, 1.0, 1.0)]
    public void SnapToGrid_SnapsToNearestGridIntersectionAcrossGridSizes(
        double normX,
        double normY,
        double width,
        double height,
        int gridSize,
        double expectedX,
        double expectedY)
    {
        var (snappedX, snappedY) = LaboratoryMapGeometry.SnapToGrid(normX, normY, width, height, gridSize);

        Assert.Equal(expectedX, snappedX, precision: 6);
        Assert.Equal(expectedY, snappedY, precision: 6);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-16)]
    public void SnapToGrid_NonPositiveGridOrCanvas_ReturnsClampedWithoutCrashing(int gridSize)
    {
        var (snappedX, snappedY) = LaboratoryMapGeometry.SnapToGrid(-0.2, 0.4321, 1000.0, 800.0, gridSize);
        Assert.Equal(0.0, snappedX, precision: 6);
        Assert.Equal(0.4321, snappedY, precision: 6);

        var (zeroCanvasX, zeroCanvasY) = LaboratoryMapGeometry.SnapToGrid(0.35, 1.5, 0.0, 800.0, 20);
        Assert.Equal(0.35, zeroCanvasX, precision: 6);
        Assert.Equal(1.0, zeroCanvasY, precision: 6);
    }

    [Fact]
    public void NudgeNormalized_MovesByKeyboardSteps_AndRespectsSnapAndEdgeClamping()
    {
        // Positive X, negative Y with grid snapping
        var (rightUpX, rightUpY) = LaboratoryMapGeometry.NudgeNormalized(
            0.5,
            0.5,
            deltaXSteps: 2,
            deltaYSteps: -1,
            canvasWidth: 1000.0,
            canvasHeight: 500.0,
            gridSize: 25,
            snapToGrid: true);

        Assert.Equal(0.55, rightUpX, precision: 6);
        Assert.Equal(0.45, rightUpY, precision: 6);

        // Negative X, positive Y without snapping preserves sub-grid offset
        var (leftDownX, leftDownY) = LaboratoryMapGeometry.NudgeNormalized(
            0.503,
            0.504,
            deltaXSteps: -1,
            deltaYSteps: 1,
            canvasWidth: 1000.0,
            canvasHeight: 1000.0,
            gridSize: 20,
            snapToGrid: false);

        Assert.Equal(0.483, leftDownX, precision: 6);
        Assert.Equal(0.524, leftDownY, precision: 6);

        // Edge clamping at [0.0, 1.0]
        var (clampedMinX, clampedMinY) = LaboratoryMapGeometry.NudgeNormalized(
            0.01,
            0.01,
            deltaXSteps: -2,
            deltaYSteps: -2,
            canvasWidth: 1000.0,
            canvasHeight: 1000.0,
            gridSize: 25);
        Assert.Equal(0.0, clampedMinX, precision: 6);
        Assert.Equal(0.0, clampedMinY, precision: 6);

        var (clampedMaxX, clampedMaxY) = LaboratoryMapGeometry.NudgeNormalized(
            0.99,
            0.99,
            deltaXSteps: 2,
            deltaYSteps: 2,
            canvasWidth: 1000.0,
            canvasHeight: 1000.0,
            gridSize: 25);
        Assert.Equal(1.0, clampedMaxX, precision: 6);
        Assert.Equal(1.0, clampedMaxY, precision: 6);
    }

    [Theory]
    [InlineData(0.1, 0.5)]
    [InlineData(0.5, 0.5)]
    [InlineData(1.0, 1.0)]
    [InlineData(2.75, 2.75)]
    [InlineData(4.0, 4.0)]
    [InlineData(12.0, 4.0)]
    [InlineData(double.NaN, 1.0)]
    [InlineData(double.PositiveInfinity, 1.0)]
    [InlineData(double.NegativeInfinity, 1.0)]
    public void ClampZoom_ClampsRangeAndHandlesNonFinite(double inputZoom, double expectedZoom)
    {
        Assert.Equal(expectedZoom, LaboratoryMapGeometry.ClampZoom(inputZoom), precision: 6);
    }

    [Fact]
    public void HitTestMarker_HandlesExactHit_ZoomAndDpiScaling_NearestTieBreaker_AndMiss()
    {
        var markerA = new MapMarkerHitTarget(Guid.NewGuid(), 0.5, 0.5, RadiusDip: 18.0);
        var markerB = new MapMarkerHitTarget(Guid.NewGuid(), 0.52, 0.5, RadiusDip: 18.0);
        var markers = new[] { markerA, markerB };

        // Exact hit on markerA at (500, 400)
        var exactHit = LaboratoryMapGeometry.HitTestMarker(
            pointerCanvasX: 500.0,
            pointerCanvasY: 400.0,
            markers,
            canvasWidth: 1000.0,
            canvasHeight: 800.0);
        Assert.Equal(markerA.PlacementId, exactHit);

        // Nearest-of-two tie-breaker: markerA at x=500, markerB at x=520, pointer at x=514 -> closer to markerB
        var nearestHit = LaboratoryMapGeometry.HitTestMarker(
            pointerCanvasX: 514.0,
            pointerCanvasY: 400.0,
            markers,
            canvasWidth: 1000.0,
            canvasHeight: 800.0);
        Assert.Equal(markerB.PlacementId, nearestHit);

        // Zoomed in (zoom = 2.0, dpiScale = 1.0) shrinks canvas hit radius from 18 to 9 -> distance 12 misses
        var zoomedInMiss = LaboratoryMapGeometry.HitTestMarker(
            pointerCanvasX: 488.0,
            pointerCanvasY: 400.0,
            [markerA],
            canvasWidth: 1000.0,
            canvasHeight: 800.0,
            zoom: 2.0,
            dpiScale: 1.0);
        Assert.Null(zoomedInMiss);

        // High DPI (zoom = 2.0, dpiScale = 2.0) restores effective radius to (18 * 2) / 2 = 18 -> distance 12 hits
        var zoomedAndDpiScaledHit = LaboratoryMapGeometry.HitTestMarker(
            pointerCanvasX: 488.0,
            pointerCanvasY: 400.0,
            [markerA],
            canvasWidth: 1000.0,
            canvasHeight: 800.0,
            zoom: 2.0,
            dpiScale: 2.0);
        Assert.Equal(markerA.PlacementId, zoomedAndDpiScaledHit);

        // Zoomed out (zoom = 0.5, dpiScale = 1.0) expands canvas hit radius to 36 -> distance 30 hits
        var zoomedOutHit = LaboratoryMapGeometry.HitTestMarker(
            pointerCanvasX: 470.0,
            pointerCanvasY: 400.0,
            [markerA],
            canvasWidth: 1000.0,
            canvasHeight: 800.0,
            zoom: 0.5,
            dpiScale: 1.0);
        Assert.Equal(markerA.PlacementId, zoomedOutHit);

        // Clear miss
        var miss = LaboratoryMapGeometry.HitTestMarker(
            pointerCanvasX: 100.0,
            pointerCanvasY: 100.0,
            markers,
            canvasWidth: 1000.0,
            canvasHeight: 800.0);
        Assert.Null(miss);

        // Invalid canvas / pointer guards
        Assert.Null(LaboratoryMapGeometry.HitTestMarker(500.0, 400.0, markers, 0.0, 800.0));
        Assert.Null(LaboratoryMapGeometry.HitTestMarker(double.NaN, 400.0, markers, 1000.0, 800.0));
    }
}
