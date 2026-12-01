using System.Globalization;

namespace Cordon.Shared.Windows;

public readonly record struct ChartPoint(double X, double Y);

/// <summary>
/// Pure geometry and accessibility helpers for bounded telemetry spark charts.
/// Never interpolates across missing/null/non-finite samples — splits series into
/// separate contiguous segments so visual gaps accurately represent missing data.
/// </summary>
public static class TelemetryChartGeometry
{
    public static IReadOnlyList<IReadOnlyList<ChartPoint>> BuildGapPreservingSegments(
        IReadOnlyList<double?> values,
        double width,
        double height,
        double minValue = 0.0,
        double maxValue = 100.0,
        double padding = 4.0)
    {
        if (values is null || values.Count == 0 || width <= 0 || height <= 0)
        {
            return Array.Empty<IReadOnlyList<ChartPoint>>();
        }

        var span = maxValue - minValue;
        if (span <= 0)
        {
            span = 100.0;
        }

        var innerHeight = Math.Max(1.0, height - padding * 2.0);
        var count = values.Count;
        var segments = new List<IReadOnlyList<ChartPoint>>();
        List<ChartPoint>? current = null;

        for (var i = 0; i < count; i++)
        {
            var raw = values[i];
            if (raw is not double val || double.IsNaN(val) || double.IsInfinity(val))
            {
                if (current is not null && current.Count > 0)
                {
                    segments.Add(current);
                    current = null;
                }

                continue;
            }

            var clamped = Math.Clamp(val, minValue, maxValue);
            var ratio = (clamped - minValue) / span;
            var x = count == 1 ? width / 2.0 : Math.Round(i * width / (count - 1), 1);
            var y = Math.Round(padding + (1.0 - ratio) * innerHeight, 1);

            current ??= new List<ChartPoint>();
            current.Add(new ChartPoint(x, y));
        }

        if (current is not null && current.Count > 0)
        {
            segments.Add(current);
        }

        return segments;
    }

    public static string BuildAccessibleSummary(
        string seriesLabel,
        string unit,
        IReadOnlyList<double?> values,
        string? rangeLabel = null)
    {
        if (values is null || values.Count == 0)
        {
            return $"{seriesLabel}: unavailable (no telemetry samples).";
        }

        var valid = new List<double>();
        var missingCount = 0;
        double? latest = null;
        foreach (var item in values)
        {
            if (item is double val && !double.IsNaN(val) && !double.IsInfinity(val))
            {
                valid.Add(val);
                latest = val;
            }
            else
            {
                missingCount++;
            }
        }

        if (valid.Count == 0 || latest is null)
        {
            return $"{seriesLabel}: unavailable (all {values.Count} samples missing).";
        }

        var min = valid.Min();
        var max = valid.Max();
        var rangeText = string.IsNullOrWhiteSpace(rangeLabel) ? string.Empty : $" over {rangeLabel}";
        var gapText = missingCount > 0 ? $", {missingCount} gap(s)" : string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{seriesLabel}: latest {latest.Value:0.#}{unit}, min {min:0.#}{unit}, max {max:0.#}{unit} ({valid.Count}/{values.Count} samples{gapText}{rangeText}).");
    }
}
