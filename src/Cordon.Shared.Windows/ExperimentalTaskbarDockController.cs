namespace Cordon.Shared.Windows;

public enum TaskbarDockMode
{
    OverlayFallback,
    ExperimentalDocked,
    TrayFallback
}

public sealed record TaskbarDockDecision(
    TaskbarDockMode Mode,
    PixelRect Bounds,
    bool Visible,
    string Reason);

/// <summary>
/// Coordinates experimental Windows taskbar docking with deterministic fallback to
/// work-area overlay or system tray modes and clean recovery on Explorer restarts.
/// </summary>
public sealed class ExperimentalTaskbarDockController
{
    public ExperimentalTaskbarDockController(bool experimentalDockingEnabled = false)
    {
        IsExperimentalDockingEnabled = experimentalDockingEnabled;
    }

    public bool IsExperimentalDockingEnabled { get; private set; }

    /// <summary>Preferred end of the taskbar for the overlay (default: end, next to the notification area).</summary>
    public DockAlignment PreferredAlignment { get; set; } = DockAlignment.End;

    public TaskbarDockMode CurrentMode { get; private set; } = TaskbarDockMode.OverlayFallback;

    public TaskbarDockDecision? LastDecision { get; private set; }

    public void SetExperimentalDockingEnabled(bool enabled)
    {
        IsExperimentalDockingEnabled = enabled;
        if (!enabled && CurrentMode == TaskbarDockMode.ExperimentalDocked)
        {
            CurrentMode = TaskbarDockMode.OverlayFallback;
        }
    }

    public TaskbarDockDecision Evaluate(
        TaskbarSnapshot? snapshot,
        int widthPx,
        int heightPx,
        bool isFullscreenAppActive,
        bool dockHostAvailable = true)
    {
        if (widthPx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(widthPx), widthPx, "Width must be positive.");
        }

        if (heightPx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(heightPx), heightPx, "Height must be positive.");
        }

        TaskbarDockDecision decision;
        if (isFullscreenAppActive)
        {
            decision = new TaskbarDockDecision(
                TaskbarDockMode.OverlayFallback,
                PixelRect.Empty,
                Visible: false,
                "fullscreen_suppressed");
        }
        else if (snapshot is null)
        {
            decision = new TaskbarDockDecision(
                TaskbarDockMode.TrayFallback,
                PixelRect.Empty,
                Visible: true,
                "taskbar_snapshot_unavailable");
        }
        else
        {
            var placement = DockGeometryCalculator.ComputeOverlayPlacement(
                snapshot.Monitor,
                snapshot.TaskbarBounds,
                snapshot.Edge,
                widthPx,
                heightPx,
                snapshot.IsAutoHide,
                reservedRegions: null,
                PreferredAlignment);

            TaskbarDockMode mode;
            if (IsExperimentalDockingEnabled &&
                dockHostAvailable &&
                placement.PlacedInsideTaskbar &&
                !snapshot.IsAutoHide)
            {
                mode = TaskbarDockMode.ExperimentalDocked;
            }
            else if (placement.FallbackToTrayRecommended)
            {
                mode = TaskbarDockMode.TrayFallback;
            }
            else
            {
                mode = TaskbarDockMode.OverlayFallback;
            }

            decision = new TaskbarDockDecision(
                mode,
                placement.OverlayBounds,
                Visible: true,
                placement.Reason);
        }

        CurrentMode = decision.Mode;
        LastDecision = decision;
        return decision;
    }

    public void OnExplorerRestarted()
    {
        CurrentMode = TaskbarDockMode.OverlayFallback;
        LastDecision = null;
    }
}
