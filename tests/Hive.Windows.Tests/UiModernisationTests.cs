using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using Cordon.Shared.Windows;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class UiModernisationTests
{
    [Fact]
    public void TelemetryChartGeometry_SplitsSegmentsAcrossMissingSamples_WithoutBridgingGaps()
    {
        double?[] samples = [10.0, 40.0, null, 80.0, double.NaN, 50.0, 90.0];

        var segments = TelemetryChartGeometry.BuildGapPreservingSegments(
            samples,
            width: 120,
            height: 40,
            minValue: 0,
            maxValue: 100);

        Assert.Equal(3, segments.Count);
        Assert.Equal(2, segments[0].Count);
        Assert.Single(segments[1]);
        Assert.Equal(2, segments[2].Count);
        Assert.True(segments[0][1].Y < segments[0][0].Y);
        Assert.True(segments[2][1].Y < segments[2][0].Y);
    }

    [Fact]
    public void TelemetryChartGeometry_ClampsValuesAndRejectsEmptyOrInvalidBounds()
    {
        Assert.Empty(TelemetryChartGeometry.BuildGapPreservingSegments(Array.Empty<double?>(), 100, 40));
        Assert.Empty(TelemetryChartGeometry.BuildGapPreservingSegments(new double?[] { 50.0 }, 0, 40));

        double?[] outOfRange = [-25.0, 150.0];
        var segments = TelemetryChartGeometry.BuildGapPreservingSegments(
            outOfRange,
            width: 100,
            height: 50,
            minValue: 0,
            maxValue: 100,
            padding: 5.0);

        Assert.Single(segments);
        Assert.Equal(45.0, segments[0][0].Y);
        Assert.Equal(5.0, segments[0][1].Y);
    }

    [Fact]
    public void TelemetryChartGeometry_BuildAccessibleSummary_ReportsRangeAndGapCount()
    {
        double?[] samples = [20.0, null, 60.0, 40.0];
        var summary = TelemetryChartGeometry.BuildAccessibleSummary("CPU", "%", samples, "15m");

        Assert.Contains("CPU: latest 40%", summary);
        Assert.Contains("min 20%", summary);
        Assert.Contains("max 60%", summary);
        Assert.Contains("3/4 samples", summary);
        Assert.Contains("1 gap(s)", summary);
        Assert.Contains("over 15m", summary);

        var allMissing = TelemetryChartGeometry.BuildAccessibleSummary("GPU", "%", new double?[] { null, null });
        Assert.Contains("unavailable", allMissing);
        Assert.Contains("2 samples missing", allMissing);
    }

    [Fact]
    public void TelemetryChartGeometry_HandlesTenThousandSamplesWithGapsWithoutBridging()
    {
        var samples = new double?[10_000];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = i % 1000 == 500
                ? null
                : 15.0 + (i % 71);
        }

        var sw = Stopwatch.StartNew();
        var segments = TelemetryChartGeometry.BuildGapPreservingSegments(
            samples,
            width: 1200,
            height: 120,
            minValue: 0,
            maxValue: 100);
        sw.Stop();

        Assert.Equal(11, segments.Count);
        Assert.Equal(9_990, segments.Sum(s => s.Count));
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected 10k sample segmentation < 2000ms, took {sw.ElapsedMilliseconds}ms");

        var prevX = -1.0;
        foreach (var segment in segments)
        {
            foreach (var pt in segment)
            {
                Assert.InRange(pt.X, 0.0, 1200.0);
                Assert.InRange(pt.Y, 0.0, 120.0);
                Assert.True(pt.X > prevX);
                prevX = pt.X;
            }
        }

        var summary = TelemetryChartGeometry.BuildAccessibleSummary("CPU", "%", samples, "24h");
        Assert.Contains("9990/10000 samples", summary);
        Assert.Contains("10 gap(s)", summary);
    }

    [Fact]
    public void UiPreferencesSnapshot_NormalizesAndParsesFromJsonSafely()
    {
        const string json = """
        {
          "UiPreferences": {
            "ThemePreference": "dark",
            "UiDensity": "Compact",
            "ReducedMotion": true,
            "HideWidgetWhenZero": true,
            "StorageWarningPercent": 12.0,
            "StorageCriticalPercent": 120.0,
            "WorkstationsSortColumn": "  Cpu ",
            "WorkstationsSortDescending": true,
            "WorkstationsHiddenColumns": ["Site", "site", "", "Agent"]
          }
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var parsed = UiPreferencesSnapshot.FromJsonElement(doc.RootElement).Normalize();

        Assert.Equal(UiPreferencesSnapshot.ThemeDark, parsed.ThemePreference);
        Assert.Equal(UiPreferencesSnapshot.DensityCompact, parsed.UiDensity);
        Assert.True(parsed.ReducedMotion);
        Assert.True(parsed.HideWidgetWhenZero);
        Assert.Equal(50.0, parsed.StorageWarningPercent);
        Assert.Equal(99.0, parsed.StorageCriticalPercent);
        Assert.Equal("Cpu", parsed.WorkstationsSortColumn);
        Assert.True(parsed.WorkstationsSortDescending);
        Assert.Equal(2, parsed.WorkstationsHiddenColumns.Length);

        using var emptyDoc = JsonDocument.Parse("{}");
        var defaults = UiPreferencesSnapshot.FromJsonElement(emptyDoc.RootElement);
        Assert.Equal(UiPreferencesSnapshot.ThemeSystem, defaults.ThemePreference);
        Assert.Equal(80.0, defaults.StorageWarningPercent);
    }

    [Fact]
    public void NotificationBadgeState_FormatsCountsAndPreservesAccessibleState()
    {
        var zero = new NotificationBadgeState { UnresolvedCount = 0 };
        Assert.False(zero.ShowBadge);
        Assert.Equal(string.Empty, zero.BadgeText);
        Assert.Contains("no pending actions", zero.AccessibleLabel);

        var capped = new NotificationBadgeState { UnresolvedCount = 142, IsConnectivityWarning = true };
        Assert.True(capped.ShowBadge);
        Assert.Equal("99+", capped.BadgeText);
        Assert.True(capped.ShowWarningIndicator);
        Assert.Contains("99+ (142) pending actions", capped.AccessibleLabel);
    }

    [Fact]
    public void TrayIconFallbackHost_RaisesOpenNotificationsRequested_OnSupportedMouseClicks()
    {
        using var host = new TrayIconFallbackHost();
        var invokedCount = 0;
        host.OpenNotificationsRequested += (_, _) => invokedCount++;

        Assert.True(host.HandleTrayCallback(TrayIconFallbackHost.WmLeftButtonUp));
        Assert.True(host.HandleTrayCallback(TrayIconFallbackHost.WmLeftButtonDoubleClick));
        Assert.True(host.HandleTrayCallback(TrayIconFallbackHost.WmRightButtonUp));
        Assert.False(host.HandleTrayCallback(0x0200)); // WM_MOUSEMOVE
        Assert.Equal(3, invokedCount);

        host.Dispose();
        Assert.False(host.HandleTrayCallback(TrayIconFallbackHost.WmLeftButtonUp));
        Assert.Equal(3, invokedCount);
    }
}
