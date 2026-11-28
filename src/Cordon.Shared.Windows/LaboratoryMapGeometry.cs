namespace Cordon.Shared.Windows;

/// <summary>
/// Represents a placed marker target on a laboratory floor plan canvas in normalized coordinates.
/// </summary>
public readonly record struct MapMarkerHitTarget(
    Guid PlacementId,
    double NormalizedX,
    double NormalizedY,
    double RadiusDip = 18.0);

/// <summary>
/// Pure, framework-neutral geometry helpers for interactive laboratory floor plan canvases.
/// </summary>
public static class LaboratoryMapGeometry
{
    public const double MinZoom = 0.5;
    public const double MaxZoom = 4.0;
    private const double DefaultNudgeStepDip = 10.0;

    /// <summary>
    /// Converts clamped normalized [0, 1] coordinates into canvas DIP coordinates.
    /// </summary>
    public static (double X, double Y) NormalizedToCanvas(
        double normX,
        double normY,
        double canvasWidth,
        double canvasHeight)
    {
        if (!IsValidCanvas(canvasWidth, canvasHeight))
        {
            return (0.0, 0.0);
        }

        return (ClampNormalized(normX) * canvasWidth, ClampNormalized(normY) * canvasHeight);
    }

    /// <summary>
    /// Converts canvas DIP coordinates into clamped normalized [0, 1] coordinates.
    /// </summary>
    public static (double NormX, double NormY) CanvasToNormalized(
        double canvasX,
        double canvasY,
        double canvasWidth,
        double canvasHeight)
    {
        if (!IsValidCanvas(canvasWidth, canvasHeight))
        {
            return (0.0, 0.0);
        }

        var normX = double.IsFinite(canvasX) ? ClampNormalized(canvasX / canvasWidth) : 0.0;
        var normY = double.IsFinite(canvasY) ? ClampNormalized(canvasY / canvasHeight) : 0.0;
        return (normX, normY);
    }

    /// <summary>
    /// Snaps normalized coordinates to the nearest canvas grid intersection and clamps to [0, 1].
    /// </summary>
    public static (double NormX, double NormY) SnapToGrid(
        double normX,
        double normY,
        double canvasWidth,
        double canvasHeight,
        int gridSize)
    {
        var clampedX = ClampNormalized(normX);
        var clampedY = ClampNormalized(normY);

        if (!IsValidCanvas(canvasWidth, canvasHeight) || gridSize <= 0)
        {
            return (clampedX, clampedY);
        }

        var (canvasX, canvasY) = NormalizedToCanvas(clampedX, clampedY, canvasWidth, canvasHeight);
        var snappedX = Math.Round(canvasX / gridSize, MidpointRounding.AwayFromZero) * gridSize;
        var snappedY = Math.Round(canvasY / gridSize, MidpointRounding.AwayFromZero) * gridSize;

        return CanvasToNormalized(snappedX, snappedY, canvasWidth, canvasHeight);
    }

    /// <summary>
    /// Nudges normalized coordinates by discrete keyboard steps along X/Y and optionally snaps to grid.
    /// </summary>
    public static (double NormX, double NormY) NudgeNormalized(
        double normX,
        double normY,
        int deltaXSteps,
        int deltaYSteps,
        double canvasWidth,
        double canvasHeight,
        int gridSize,
        bool snapToGrid = true)
    {
        var clampedX = ClampNormalized(normX);
        var clampedY = ClampNormalized(normY);

        if (!IsValidCanvas(canvasWidth, canvasHeight))
        {
            return (clampedX, clampedY);
        }

        var stepDip = gridSize > 0 ? (double)gridSize : DefaultNudgeStepDip;
        var (canvasX, canvasY) = NormalizedToCanvas(clampedX, clampedY, canvasWidth, canvasHeight);
        var nudgedX = canvasX + (deltaXSteps * stepDip);
        var nudgedY = canvasY + (deltaYSteps * stepDip);

        if (snapToGrid && gridSize > 0)
        {
            nudgedX = Math.Round(nudgedX / gridSize, MidpointRounding.AwayFromZero) * gridSize;
            nudgedY = Math.Round(nudgedY / gridSize, MidpointRounding.AwayFromZero) * gridSize;
        }

        return CanvasToNormalized(nudgedX, nudgedY, canvasWidth, canvasHeight);
    }

    /// <summary>
    /// Clamps a zoom factor to [MinZoom, MaxZoom], defaulting non-finite values to 1.0.
    /// </summary>
    public static double ClampZoom(double zoom)
    {
        if (!double.IsFinite(zoom))
        {
            return 1.0;
        }

        return Math.Clamp(zoom, MinZoom, MaxZoom);
    }

    /// <summary>
    /// Finds the nearest marker hit target within its zoom- and DPI-scaled hit radius.
    /// </summary>
    public static Guid? HitTestMarker(
        double pointerCanvasX,
        double pointerCanvasY,
        IEnumerable<MapMarkerHitTarget> markers,
        double canvasWidth,
        double canvasHeight,
        double zoom = 1.0,
        double dpiScale = 1.0)
    {
        if (markers is null ||
            !IsValidCanvas(canvasWidth, canvasHeight) ||
            !double.IsFinite(pointerCanvasX) ||
            !double.IsFinite(pointerCanvasY))
        {
            return null;
        }

        var safeZoom = ClampZoom(zoom);
        var safeDpiScale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0;

        Guid? bestPlacementId = null;
        var bestDistanceSquared = double.MaxValue;

        foreach (var marker in markers)
        {
            if (!double.IsFinite(marker.RadiusDip) || marker.RadiusDip <= 0)
            {
                continue;
            }

            var (markerX, markerY) = NormalizedToCanvas(
                marker.NormalizedX,
                marker.NormalizedY,
                canvasWidth,
                canvasHeight);

            var effectiveRadius = (marker.RadiusDip * safeDpiScale) / safeZoom;
            var dx = pointerCanvasX - markerX;
            var dy = pointerCanvasY - markerY;
            var distanceSquared = (dx * dx) + (dy * dy);
            var radiusSquared = effectiveRadius * effectiveRadius;

            if (distanceSquared <= radiusSquared && distanceSquared < bestDistanceSquared)
            {
                bestDistanceSquared = distanceSquared;
                bestPlacementId = marker.PlacementId;
            }
        }

        return bestPlacementId;
    }

    private static bool IsValidCanvas(double canvasWidth, double canvasHeight) =>
        double.IsFinite(canvasWidth) &&
        canvasWidth > 0 &&
        double.IsFinite(canvasHeight) &&
        canvasHeight > 0;

    private static double ClampNormalized(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;
}
