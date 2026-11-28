using System.Diagnostics;
using Cordon.Shared.Windows;
using Hive.Windows.RemoteAccess;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class ExtensionsWindowsTests
{
    private static TaskbarSnapshot CreateStandardBottomTaskbarSnapshot(bool isAutoHide = false)
    {
        var monitorBounds = new PixelRect(0, 0, 1920, 1080);
        var workArea = isAutoHide
            ? monitorBounds
            : new PixelRect(0, 0, 1920, 1032);
        var taskbarBounds = isAutoHide
            ? new PixelRect(0, 1078, 1920, 2)
            : new PixelRect(0, 1032, 1920, 48);

        return new TaskbarSnapshot(
            new MonitorWorkArea(monitorBounds, workArea, DpiScale: 1.0),
            taskbarBounds,
            TaskbarEdge.Bottom,
            isAutoHide);
    }

    [Fact]
    public void ExperimentalTaskbarDockController_DisabledByDefault_UsesOverlayFallbackEvenWhenSpaceExists()
    {
        var controller = new ExperimentalTaskbarDockController();
        var snapshot = CreateStandardBottomTaskbarSnapshot();

        Assert.False(controller.IsExperimentalDockingEnabled);

        var decision = controller.Evaluate(snapshot, widthPx: 44, heightPx: 36, isFullscreenAppActive: false);

        Assert.Equal(TaskbarDockMode.OverlayFallback, decision.Mode);
        Assert.True(decision.Visible);
        Assert.False(decision.Bounds.IsEmpty);
        Assert.Equal(TaskbarDockMode.OverlayFallback, controller.CurrentMode);
    }

    [Fact]
    public void ExperimentalTaskbarDockController_Enabled_DocksInsideTaskbar()
    {
        var controller = new ExperimentalTaskbarDockController(experimentalDockingEnabled: true);
        var snapshot = CreateStandardBottomTaskbarSnapshot();

        Assert.True(controller.IsExperimentalDockingEnabled);

        var decision = controller.Evaluate(snapshot, widthPx: 44, heightPx: 36, isFullscreenAppActive: false);

        Assert.Equal(TaskbarDockMode.ExperimentalDocked, decision.Mode);
        Assert.True(decision.Visible);
        Assert.True(snapshot.TaskbarBounds!.Value.Contains(decision.Bounds));
        Assert.Equal(TaskbarDockMode.ExperimentalDocked, controller.CurrentMode);
    }

    [Fact]
    public void ExperimentalTaskbarDockController_AutoHide_UsesOverlayFallbackEvenWhenEnabled()
    {
        var controller = new ExperimentalTaskbarDockController(experimentalDockingEnabled: true);
        var snapshot = CreateStandardBottomTaskbarSnapshot(isAutoHide: true);

        var decision = controller.Evaluate(snapshot, widthPx: 44, heightPx: 36, isFullscreenAppActive: false);

        Assert.Equal(TaskbarDockMode.OverlayFallback, decision.Mode);
        Assert.True(decision.Visible);
        Assert.False(decision.Bounds.IsEmpty);
    }

    [Fact]
    public void ExperimentalTaskbarDockController_MissingSnapshot_UsesTrayFallback()
    {
        var controller = new ExperimentalTaskbarDockController(experimentalDockingEnabled: true);

        var decision = controller.Evaluate(snapshot: null, widthPx: 44, heightPx: 36, isFullscreenAppActive: false);

        Assert.Equal(TaskbarDockMode.TrayFallback, decision.Mode);
        Assert.Equal(PixelRect.Empty, decision.Bounds);
        Assert.True(decision.Visible);
        Assert.Equal("taskbar_snapshot_unavailable", decision.Reason);
    }

    [Fact]
    public void ExperimentalTaskbarDockController_FullscreenActive_SuppressesVisibility()
    {
        var controller = new ExperimentalTaskbarDockController(experimentalDockingEnabled: true);
        var snapshot = CreateStandardBottomTaskbarSnapshot();

        var decision = controller.Evaluate(snapshot, widthPx: 44, heightPx: 36, isFullscreenAppActive: true);

        Assert.Equal(TaskbarDockMode.OverlayFallback, decision.Mode);
        Assert.Equal(PixelRect.Empty, decision.Bounds);
        Assert.False(decision.Visible);
        Assert.Equal("fullscreen_suppressed", decision.Reason);
    }

    [Fact]
    public void ExperimentalTaskbarDockController_OnExplorerRestarted_ResetsToOverlayFallbackUntilNextEvaluate()
    {
        var controller = new ExperimentalTaskbarDockController(experimentalDockingEnabled: true);
        var snapshot = CreateStandardBottomTaskbarSnapshot();

        var docked = controller.Evaluate(snapshot, widthPx: 44, heightPx: 36, isFullscreenAppActive: false);
        Assert.Equal(TaskbarDockMode.ExperimentalDocked, docked.Mode);
        Assert.Equal(TaskbarDockMode.ExperimentalDocked, controller.CurrentMode);

        controller.OnExplorerRestarted();

        Assert.Equal(TaskbarDockMode.OverlayFallback, controller.CurrentMode);
        Assert.Null(controller.LastDecision);

        var reEvaluated = controller.Evaluate(snapshot, widthPx: 44, heightPx: 36, isFullscreenAppActive: false);
        Assert.Equal(TaskbarDockMode.ExperimentalDocked, reEvaluated.Mode);
        Assert.Equal(TaskbarDockMode.ExperimentalDocked, controller.CurrentMode);
    }

    [Fact]
    public void ExperimentalTaskbarDockController_RejectsNonPositiveDimensions()
    {
        var controller = new ExperimentalTaskbarDockController();
        var snapshot = CreateStandardBottomTaskbarSnapshot();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            controller.Evaluate(snapshot, widthPx: 0, heightPx: 36, isFullscreenAppActive: false));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            controller.Evaluate(snapshot, widthPx: 44, heightPx: -1, isFullscreenAppActive: false));
    }

    [Theory]
    [InlineData("ws01")]
    [InlineData("WS-LAB-01.cordon.local")]
    public void NativeRemoteAssistanceLauncher_ValidHostnameAndFqdn_BuildsHardenedStartInfo(string hostname)
    {
        var startInfo = NativeRemoteAssistanceLauncher.BuildStartInfo(hostname);

        Assert.Equal("msra.exe", startInfo.FileName);
        Assert.False(startInfo.UseShellExecute);
        Assert.Equal(["/offerra", hostname], startInfo.ArgumentList);

        ProcessStartInfo? captured = null;
        var launched = NativeRemoteAssistanceLauncher.Launch(
            hostname,
            psi =>
            {
                captured = psi;
                return true;
            });

        Assert.True(launched);
        Assert.NotNull(captured);
        Assert.Equal("msra.exe", captured!.FileName);
        Assert.False(captured.UseShellExecute);
        Assert.Equal(["/offerra", hostname], captured.ArgumentList);
    }

    [Theory]
    [InlineData("host & calc")]
    [InlineData("host /novice")]
    [InlineData("../evil")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("host\"quote")]
    [InlineData("host|cmd")]
    [InlineData("host;cmd")]
    [InlineData("/offerra")]
    [InlineData("-badhost")]
    [InlineData("host\n")]
    public void NativeRemoteAssistanceLauncher_InjectionOrInvalidHostname_ThrowsArgumentException(string badHostname)
    {
        Assert.Throws<ArgumentException>(() => NativeRemoteAssistanceLauncher.BuildStartInfo(badHostname));
        Assert.Throws<ArgumentException>(() => NativeRemoteAssistanceLauncher.Launch(badHostname, _ => true));
    }

    [Fact]
    public void NativeRemoteAssistanceLauncher_NullHostname_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => NativeRemoteAssistanceLauncher.BuildStartInfo(null!));
        Assert.Throws<ArgumentException>(() => NativeRemoteAssistanceLauncher.Launch(null!, _ => true));
    }
}
