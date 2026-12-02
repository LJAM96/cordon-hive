using System.Runtime.InteropServices;
using Cordon.Shared.Windows;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using WinRT.Interop;

namespace Hive.App.Views;

public sealed record WidgetPreviewItem(string Title, string MetaText);

public sealed partial class NotificationWidgetWindow : Window, IWidgetHost
{
    private const double CollapsedWidthDip = 82.0;
    private const double CollapsedHeightDip = 34.0;
    private const double ExpandedWidthDip = 320.0;
    private const double ExpandedHeightDip = 264.0;
    private const double FlyoutGapDip = 4.0;
    private const int TapDisambiguationMs = 240;

    private const int GwlExStyle = -20;
    private static readonly IntPtr WsExToolWindow = new(0x00000080L);
    private static readonly IntPtr WsExNoActivate = new(0x08000000L);

    private readonly DispatcherTimer _autoCollapseTimer;
    private readonly DispatcherTimer _singleTapTimer;
    private readonly DispatcherTimer _placementWatchdogTimer;
    private readonly ExperimentalTaskbarDockController _dockController = new(experimentalDockingEnabled: false);
    private TrayIconFallbackHost? _trayFallback;
    private TaskbarSnapshot? _lastSnapshot;
    private PixelRect _collapsedBounds = PixelRect.Empty;
    private bool _usingTrayFallback;
    private bool _hasShown;
    private bool _hideWhenZero;
    private bool _disposed;

    public NotificationBadgeState BadgeState { get; } = new();

    public bool IsUsingTrayFallback => _usingTrayFallback;

    public TaskbarDockMode CurrentDockMode => _dockController.CurrentMode;

    public event EventHandler? OpenNotificationsRequested;
    public event EventHandler? ExitApplicationRequested;

    public NotificationWidgetWindow()
    {
        InitializeComponent();

        _autoCollapseTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(10)
        };
        _autoCollapseTimer.Tick += AutoCollapseTimer_Tick;

        _singleTapTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(TapDisambiguationMs)
        };
        _singleTapTimer.Tick += SingleTapTimer_Tick;

        _placementWatchdogTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _placementWatchdogTimer.Tick += PlacementWatchdogTimer_Tick;

        ConfigureAppWindow();
        ApplyVisualBadgeState();

        Activated += NotificationWidgetWindow_Activated;
        Closed += NotificationWidgetWindow_Closed;
    }

    public void UpdateBadge(int unresolvedCount, bool isConnectivityWarning)
    {
        if (_disposed)
        {
            return;
        }

        BadgeState.UnresolvedCount = unresolvedCount;
        BadgeState.IsConnectivityWarning = isConnectivityWarning;
        ApplyVisualBadgeState();

        if (_usingTrayFallback)
        {
            _trayFallback?.UpdateBadge(BadgeState.UnresolvedCount, BadgeState.ShowWarningIndicator);
        }

        if (_hasShown)
        {
            RefreshPlacement();
        }
    }

    public void UpdateStatus(
        int unresolvedCount,
        bool isConnectivityWarning,
        bool isStale,
        IReadOnlyList<WidgetPreviewItem> previewItems,
        bool hideWhenZero = false)
    {
        if (_disposed)
        {
            return;
        }

        _hideWhenZero = hideWhenZero;
        BadgeState.UnresolvedCount = unresolvedCount;
        BadgeState.IsConnectivityWarning = isConnectivityWarning;
        BadgeState.IsStale = isStale;

        PreviewItemsControl.ItemsSource = previewItems;
        FlyoutEmptyText.Visibility = previewItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        ApplyVisualBadgeState();

        if (_usingTrayFallback)
        {
            _trayFallback?.UpdateBadge(BadgeState.UnresolvedCount, BadgeState.ShowWarningIndicator);
        }

        if (_hasShown)
        {
            RefreshPlacement();
        }
    }

    public void SetExperimentalDockingEnabled(bool enabled)
    {
        if (_disposed)
        {
            return;
        }

        _dockController.SetExperimentalDockingEnabled(enabled);
        if (_hasShown)
        {
            RefreshPlacement();
        }
    }

    public void ShowAtTaskbar()
    {
        if (_disposed)
        {
            return;
        }

        _hasShown = true;
        if (!_placementWatchdogTimer.IsEnabled)
        {
            _placementWatchdogTimer.Start();
        }

        RefreshPlacement();
    }

    public void RefreshPlacement()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (_hideWhenZero && BadgeState.UnresolvedCount == 0 && !BadgeState.ShowWarningIndicator)
            {
                HideOverlayForSuppression();
                return;
            }

            var snapshot = TaskbarLocator.CapturePrimary();
            _lastSnapshot = snapshot;

            var collapsedW = Math.Max(48, DockGeometryCalculator.DipsToPixels(CollapsedWidthDip, snapshot.Monitor.DpiScale));
            var collapsedH = Math.Max(28, DockGeometryCalculator.DipsToPixels(CollapsedHeightDip, snapshot.Monitor.DpiScale));

            var isFullscreenOrBusy = TaskbarLocator.IsFullscreenOrBusy();
            var decision = _dockController.Evaluate(
                snapshot,
                collapsedW,
                collapsedH,
                isFullscreenAppActive: isFullscreenOrBusy && !BadgeState.IsFlyoutOpen,
                dockHostAvailable: true);

            _collapsedBounds = decision.Bounds;

            if (!decision.Visible)
            {
                HideOverlayForSuppression();
                return;
            }

            if (decision.Mode == TaskbarDockMode.TrayFallback || decision.Bounds.IsEmpty)
            {
                ActivateTrayFallback();
                return;
            }

            DeactivateTrayFallback();
            PositionAppWindow(BadgeState.IsFlyoutOpen ? ComputeExpandedRect(snapshot, decision.Bounds) : decision.Bounds);
            AppWindow.Show(false);
        }
        catch
        {
            _dockController.OnExplorerRestarted();
            ActivateTrayFallback();
        }
    }

    public void ShowFlyout()
    {
        if (_disposed)
        {
            return;
        }

        if (_usingTrayFallback)
        {
            _trayFallback?.ShowFlyout();
            OpenNotificationsRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        BadgeState.IsFlyoutOpen = true;
        FlyoutPanel.Visibility = Visibility.Visible;

        if (_lastSnapshot is { } snapshot && !_collapsedBounds.IsEmpty)
        {
            var expanded = ComputeExpandedRect(snapshot, _collapsedBounds);
            PositionAppWindow(expanded);
        }

        ResetAutoCollapseTimer();
    }

    public void HideFlyout()
    {
        if (_disposed)
        {
            return;
        }

        _autoCollapseTimer.Stop();
        BadgeState.IsFlyoutOpen = false;
        FlyoutPanel.Visibility = Visibility.Collapsed;

        if (_usingTrayFallback)
        {
            _trayFallback?.HideFlyout();
            return;
        }

        if (!_collapsedBounds.IsEmpty)
        {
            PositionAppWindow(_collapsedBounds);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopAndUnsubscribeTimers();
        Activated -= NotificationWidgetWindow_Activated;

        DeactivateTrayFallback();

        try
        {
            Close();
        }
        catch
        {
            // Ignore close errors if window was already torn down.
        }
    }

    private void ConfigureAppWindow()
    {
        try
        {
            AppWindow.IsShownInSwitchers = false;
            AppWindow.Title = "Cordon Hive Notifications";

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsResizable = false;
                presenter.IsMinimizable = false;
                presenter.IsMaximizable = false;
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsAlwaysOnTop = true;
            }

            ApplyNoActivateExtendedStyle();
        }
        catch
        {
            // Overlay presenter errors will fall back to TrayIconFallbackHost when RefreshPlacement runs.
        }
    }

    private void ApplyNoActivateExtendedStyle()
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var current = NativeMethods.GetWindowLongPtrW(hwnd, GwlExStyle);
            var desired = new IntPtr(current.ToInt64() | WsExToolWindow.ToInt64() | WsExNoActivate.ToInt64());
            if (desired != current)
            {
                NativeMethods.SetWindowLongPtrW(hwnd, GwlExStyle, desired);
            }
        }
        catch
        {
            // Ignore style hardening failure on unsupported window hosts.
        }
    }

    private void PositionAppWindow(PixelRect bounds)
    {
        if (bounds.IsEmpty)
        {
            return;
        }

        AppWindow.MoveAndResize(new RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height));
    }

    private PixelRect ComputeExpandedRect(TaskbarSnapshot snapshot, PixelRect collapsed)
    {
        var expandedW = Math.Max(collapsed.Width, DockGeometryCalculator.DipsToPixels(ExpandedWidthDip, snapshot.Monitor.DpiScale));
        var expandedH = Math.Max(collapsed.Height, DockGeometryCalculator.DipsToPixels(ExpandedHeightDip, snapshot.Monitor.DpiScale));
        var gap = Math.Max(2, DockGeometryCalculator.DipsToPixels(FlyoutGapDip, snapshot.Monitor.DpiScale));

        var monitor = snapshot.Monitor.MonitorBounds;
        var x = collapsed.Right - expandedW;
        var y = snapshot.Edge == TaskbarEdge.Top
            ? collapsed.Y
            : collapsed.Bottom - expandedH;

        if (snapshot.Edge == TaskbarEdge.Top)
        {
            Grid.SetRow(WidgetPillButton, 0);
            Grid.SetRow(FlyoutPanel, 1);
            FlyoutPanel.Margin = new Thickness(0, gap, 0, 0);
            WidgetPillButton.VerticalAlignment = VerticalAlignment.Top;
        }
        else
        {
            Grid.SetRow(FlyoutPanel, 0);
            Grid.SetRow(WidgetPillButton, 1);
            FlyoutPanel.Margin = new Thickness(0, 0, 0, gap);
            WidgetPillButton.VerticalAlignment = VerticalAlignment.Bottom;
        }

        var clampedW = Math.Min(expandedW, Math.Max(1, monitor.Width));
        var clampedH = Math.Min(expandedH, Math.Max(1, monitor.Height));
        var maxX = Math.Max(monitor.X, monitor.Right - clampedW);
        var maxY = Math.Max(monitor.Y, monitor.Bottom - clampedH);

        return new PixelRect(
            Math.Clamp(x, monitor.X, maxX),
            Math.Clamp(y, monitor.Y, maxY),
            clampedW,
            clampedH);
    }

    private void HideOverlayForSuppression()
    {
        _autoCollapseTimer.Stop();
        BadgeState.IsFlyoutOpen = false;
        FlyoutPanel.Visibility = Visibility.Collapsed;
        DeactivateTrayFallback();

        try
        {
            AppWindow.Hide();
        }
        catch
        {
            // Ignore hide errors when window cannot be hidden.
        }
    }

    private void ActivateTrayFallback()
    {
        _usingTrayFallback = true;
        _autoCollapseTimer.Stop();
        BadgeState.IsFlyoutOpen = false;
        FlyoutPanel.Visibility = Visibility.Collapsed;

        try
        {
            AppWindow.Hide();
        }
        catch
        {
            // Ignore hide errors when window cannot be positioned.
        }

        if (_trayFallback is null)
        {
            _trayFallback = new TrayIconFallbackHost();
            _trayFallback.OpenNotificationsRequested += TrayFallback_OpenNotificationsRequested;
        }

        _trayFallback.UpdateBadge(BadgeState.UnresolvedCount, BadgeState.ShowWarningIndicator);
    }

    private void DeactivateTrayFallback()
    {
        _usingTrayFallback = false;
        if (_trayFallback is not null)
        {
            _trayFallback.OpenNotificationsRequested -= TrayFallback_OpenNotificationsRequested;
            _trayFallback.Dispose();
            _trayFallback = null;
        }
    }

    private void TrayFallback_OpenNotificationsRequested(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_disposed)
            {
                OpenNotificationsRequested?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    private void ApplyVisualBadgeState()
    {
        CountBadgeText.Text = BadgeState.BadgeText;
        CountBadgeBorder.Visibility = BadgeState.ShowBadge ? Visibility.Visible : Visibility.Collapsed;
        WarningIndicatorIcon.Visibility = BadgeState.ShowWarningIndicator ? Visibility.Visible : Visibility.Collapsed;
        FlyoutWarningBanner.Visibility = BadgeState.ShowWarningIndicator ? Visibility.Visible : Visibility.Collapsed;

        FlyoutSubtitleText.Text = BadgeState.UnresolvedCount switch
        {
            0 => "No pending actions",
            1 => "1 pending action",
            <= 99 => $"{BadgeState.UnresolvedCount} pending actions",
            _ => $"99+ ({BadgeState.UnresolvedCount}) pending actions"
        };

        AutomationProperties.SetName(WidgetPillButton, BadgeState.AccessibleLabel);
    }

    private void ResetAutoCollapseTimer()
    {
        _autoCollapseTimer.Stop();
        if (BadgeState.IsFlyoutOpen && !_disposed)
        {
            _autoCollapseTimer.Start();
        }
    }

    private void AutoCollapseTimer_Tick(object? sender, object e)
    {
        // Collapsing the flyout on idle NEVER acknowledges or completes any notification.
        HideFlyout();
    }

    private void SingleTapTimer_Tick(object? sender, object e)
    {
        _singleTapTimer.Stop();
        if (_disposed)
        {
            return;
        }

        if (BadgeState.IsFlyoutOpen)
        {
            HideFlyout();
        }
        else
        {
            ShowFlyout();
        }
    }

    private void PlacementWatchdogTimer_Tick(object? sender, object e)
    {
        if (!_disposed && _hasShown && !BadgeState.IsFlyoutOpen)
        {
            RefreshPlacement();
        }
    }

    private void WidgetPillButton_Click(object sender, RoutedEventArgs e)
    {
        _singleTapTimer.Stop();
        _singleTapTimer.Start();
    }

    private void WidgetPillButton_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        _singleTapTimer.Stop();
        HideFlyout();
        OpenNotificationsRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void NotificationWidgetWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated && BadgeState.IsFlyoutOpen)
        {
            // Click-outside collapses flyout while preserving all unresolved notification counts.
            HideFlyout();
        }
    }

    private void CollapseButton_Click(object sender, RoutedEventArgs e)
    {
        HideFlyout();
    }

    private void OpenNotificationsButton_Click(object sender, RoutedEventArgs e)
    {
        HideFlyout();
        OpenNotificationsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ExitApplicationButton_Click(object sender, RoutedEventArgs e)
    {
        HideFlyout();
        ExitApplicationRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (BadgeState.IsFlyoutOpen)
        {
            ResetAutoCollapseTimer();
        }
    }

    private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (BadgeState.IsFlyoutOpen)
        {
            ResetAutoCollapseTimer();
        }
    }

    private void NotificationWidgetWindow_Closed(object sender, WindowEventArgs args)
    {
        _disposed = true;
        StopAndUnsubscribeTimers();
        Activated -= NotificationWidgetWindow_Activated;
        DeactivateTrayFallback();
    }

    private void StopAndUnsubscribeTimers()
    {
        _autoCollapseTimer.Stop();
        _autoCollapseTimer.Tick -= AutoCollapseTimer_Tick;

        _singleTapTimer.Stop();
        _singleTapTimer.Tick -= SingleTapTimer_Tick;

        _placementWatchdogTimer.Stop();
        _placementWatchdogTimer.Tick -= PlacementWatchdogTimer_Tick;
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    }
}
