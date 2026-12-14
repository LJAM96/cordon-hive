using Hive.App.Services;
using Hive.App.ViewModels;
using Hive.Domain.Devices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace Hive.App.Views;

public sealed partial class WorkstationsPage : Page
{
    public WorkstationsViewModel ViewModel => App.WorkstationsViewModel;

    public WorkstationsPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    private DataTemplate? _fleetTableTemplate;

    private void FleetViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _fleetTableTemplate ??= WorkstationsListView.ItemTemplate;
        var compact = e.NewSize.Width < 1040;
        FleetLayout.MinWidth = compact ? 0 : e.NewSize.Width;
        FleetLayout.Width = compact ? e.NewSize.Width : double.NaN;
        FleetTableHeader.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        FleetCompactSort.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;

        var template = compact
            ? (DataTemplate)WorkstationsListView.Resources["CompactFleetRow"]
            : _fleetTableTemplate;
        if (WorkstationsListView.ItemTemplate != template)
        {
            WorkstationsListView.ItemTemplate = template;
        }
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var previousSelectedId = ViewModel.SelectedWorkstation?.DeviceId;
        await ViewModel.LoadCommand.ExecuteAsync(null);
        if (previousSelectedId.HasValue && ViewModel.SelectedWorkstation is { } restored)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                WorkstationsListView.ScrollIntoView(restored, ScrollIntoViewAlignment.Leading);
            });
        }
    }

    private void SortHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } &&
            Enum.TryParse<WorkstationSortColumn>(tag, ignoreCase: true, out var column))
        {
            ViewModel.SortBy(column);
        }
    }

    private void OpenWorkstationDetailButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is WorkstationItemViewModel item)
        {
            ViewModel.SelectedWorkstation = item;
            App.MainWindowInstance?.NavigateToWorkstationDetail(item.DeviceId);
        }
    }

    private void WorkstationsListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsInsideInteractiveChild(dep))
        {
            return;
        }

        if (ViewModel.SelectedWorkstation is { } selected)
        {
            App.MainWindowInstance?.NavigateToWorkstationDetail(selected.DeviceId);
        }
    }

    private void WorkstationsListView_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel.SelectedWorkstation is { } selected)
        {
            e.Handled = true;
            App.MainWindowInstance?.NavigateToWorkstationDetail(selected.DeviceId);
        }
    }

    private async void BulkWakeButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel.FilteredWorkstations.Where(w => w.IsSelectedForBulk).ToList();
        if (selected.Count == 0 || XamlRoot is null)
        {
            return;
        }

        var distinctSites = selected.Select(s => s.SiteId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinctSites.Count != 1)
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Warning,
                "Bulk Wake Requires Single Site",
                $"Selected workstations span {distinctSites.Count} sites ({string.Join(", ", distinctSites)}). Filter or select within one site.");
            return;
        }

        var siteId = distinctSites[0];
        var previewNames = string.Join(", ", selected.Take(6).Select(s => s.DisplayName)) +
                           (selected.Count > 6 ? $" (+{selected.Count - 6} more)" : string.Empty);

        var reason = await WorkstationDialogHelper.PromptReasonDialogAsync(
            XamlRoot,
            $"Bulk Wake on LAN ({selected.Count} Target(s))",
            $"Targets: {previewNames}.\nWake success is confirmed only when fresh heartbeats arrive; relays and protected/online gates remain enforced per device.",
            $"Confirm Wake ({selected.Count})");
        if (string.IsNullOrWhiteSpace(reason))
        {
            return;
        }

        var resp = await ViewModel.RequestBulkWakeAsync(siteId, selected.Select(s => s.DeviceId).ToArray(), reason);
        if (!resp.IsSuccess || resp.Value is null)
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Error,
                "Bulk Wake Rejected",
                resp.ErrorMessage ?? "Server declined bulk Wake on LAN request.");
            return;
        }

        var b = resp.Value;
        var rejectDetail = b.Rejections.Count > 0 ? $" Rejections: {string.Join("; ", b.Rejections.Take(4))}" : string.Empty;
        ViewModel.SetActionFeedback(
            b.RejectedCount > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
            $"Bulk Wake Batch {b.BatchId:D}",
            $"Accepted {b.AcceptedCount} target(s), rejected {b.RejectedCount}.{rejectDetail}");
    }

    private async void RemoteActionButton_Click(object sender, RoutedEventArgs e)
    {
        // Row action clicks must NOT alter SelectedWorkstation or trigger detail navigation.
        if ((sender as FrameworkElement)?.DataContext is not WorkstationItemViewModel item)
        {
            return;
        }

        if (item.Connectivity == ConnectivityState.Stale)
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Informational,
                $"Rechecking {item.DisplayName}",
                "Connectivity is Stale/Unknown — refreshing fleet heartbeat state before permitting RDP or Wake on LAN.");
            await ViewModel.LoadCommand.ExecuteAsync(null);
            return;
        }

        if (item.Connectivity == ConnectivityState.Online)
        {
            await HandleRowRdpAsync(item);
            return;
        }

        await HandleRowWakeAsync(item);
    }

    private async Task HandleRowRdpAsync(WorkstationItemViewModel item)
    {
        if (item.IsProtected)
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Warning,
                $"RDP Blocked on {item.DisplayName}",
                item.ProtectionTooltip);
            return;
        }

        var reason = await WorkstationDialogHelper.PromptReasonDialogAsync(
            XamlRoot,
            $"LAN RDP — {item.DisplayName}",
            $"Enter the operational reason for launching an audited LAN RDP session to {item.DisplayName} ({item.SiteId}).",
            "Check Policy & Continue");
        if (string.IsNullOrWhiteSpace(reason))
        {
            return;
        }

        var authResp = await ViewModel.RequestRowRdpAsync(item.DeviceId, reason);
        if (!authResp.IsSuccess || authResp.Value is null)
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Error,
                $"RDP Policy Denied — {item.DisplayName}",
                authResp.ErrorMessage ?? "Server denied RDP authorization.");
            return;
        }

        if (!authResp.Value.Allowed)
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Warning,
                $"RDP Blocked — {item.DisplayName}",
                authResp.Value.BlockedReason ?? "Policy blocked RDP launch.");
            return;
        }

        if (string.IsNullOrWhiteSpace(authResp.Value.ApprovedHostname))
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Error,
                $"RDP Blocked — {item.DisplayName}",
                "Server did not return an approved LAN hostname.");
            return;
        }

        var confirmed = await WorkstationDialogHelper.ConfirmRdpLaunchDialogAsync(XamlRoot, authResp.Value, isAssisted: false);
        if (!confirmed)
        {
            return;
        }

        var launch = await Win32RdpLauncher.LaunchLanRdpAsync(authResp.Value.ApprovedHostname, authResp.Value.RdpPort);
        ViewModel.SetActionFeedback(
            launch.Launched ? InfoBarSeverity.Success : InfoBarSeverity.Error,
            launch.Launched ? $"RDP Launched — {item.DisplayName}" : $"RDP Launch Failed — {item.DisplayName}",
            launch.ErrorMessage ?? "LAN RDP session initiated.");
    }

    private async Task HandleRowWakeAsync(WorkstationItemViewModel item)
    {
        var capNote = string.Empty;
        var capResp = await App.ApiClient.GetWakeCapabilityAsync(item.DeviceId);
        if (capResp.IsSuccess && capResp.Value is { } cap)
        {
            capNote = $"\nTarget subnet/relay: {cap.SubnetCidr} · Approved: {cap.IsApproved}";
        }

        var reason = await WorkstationDialogHelper.PromptReasonDialogAsync(
            XamlRoot,
            $"Wake on LAN — {item.DisplayName}",
            $"Offline ≠ Powered Off. Queuing Wake on LAN sends a signed permit to an approved same-subnet relay (1 target).{capNote}\nWake success is only confirmed after a fresh authenticated heartbeat (never auto-launches RDP).",
            "Send Wake Request");
        if (string.IsNullOrWhiteSpace(reason))
        {
            return;
        }

        var wakeResp = await ViewModel.RequestRowWakeAsync(item.DeviceId, reason);
        if (!wakeResp.IsSuccess || wakeResp.Value is null)
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Error,
                $"Wake Rejected — {item.DisplayName}",
                wakeResp.ErrorMessage ?? "Wake request could not be queued.");
            return;
        }

        ViewModel.SetActionFeedback(
            InfoBarSeverity.Success,
            $"Wake Queued — {item.DisplayName}",
            $"Request {wakeResp.Value.WakeRequestId:D} state: {wakeResp.Value.State}. Monitor heartbeat to confirm the workstation comes online.");
    }

    private string? _resizingColumnKey;
    private double _resizeStartX;
    private double _resizeStartWidth;

    private void ColumnResizeGrip_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Border { Child: Border line } && Application.Current.Resources.TryGetValue("HiveAccentBrush", out var brushObj) && brushObj is Microsoft.UI.Xaml.Media.Brush accent)
        {
            line.Background = accent;
            line.Width = 2;
        }
    }

    private void ColumnResizeGrip_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_resizingColumnKey is null && sender is Border { Child: Border line } && Application.Current.Resources.TryGetValue("HiveBorderBrush", out var brushObj) && brushObj is Microsoft.UI.Xaml.Media.Brush border)
        {
            line.Background = border;
            line.Width = 1;
        }
    }

    private void ColumnResizeGrip_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Border grip && grip.Tag is string columnKey)
        {
            _resizingColumnKey = columnKey;
            _resizeStartX = e.GetCurrentPoint(this).Position.X;
            _resizeStartWidth = ViewModel.ColumnWidths.GetWidth(columnKey);
            grip.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void ColumnResizeGrip_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_resizingColumnKey is null)
        {
            return;
        }

        var currentX = e.GetCurrentPoint(this).Position.X;
        ViewModel.ColumnWidths.SetWidth(_resizingColumnKey, _resizeStartWidth + (currentX - _resizeStartX));
        e.Handled = true;
    }

    private void ColumnResizeGrip_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Border grip)
        {
            EndColumnResize(grip, e.Pointer);
        }
    }

    private void ColumnResizeGrip_PointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Border grip)
        {
            EndColumnResize(grip, null);
        }
    }

    private void ColumnResizeGrip_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        if (sender is Border grip && grip.Tag is string columnKey)
        {
            ViewModel.ColumnWidths.Reset(columnKey);
            e.Handled = true;
        }
    }

    private void EndColumnResize(Border grip, Microsoft.UI.Xaml.Input.Pointer? pointer)
    {
        if (pointer is not null)
        {
            grip.ReleasePointerCapture(pointer);
        }

        _resizingColumnKey = null;
        if (grip.Child is Border line && Application.Current.Resources.TryGetValue("HiveBorderBrush", out var brushObj) && brushObj is Microsoft.UI.Xaml.Media.Brush border)
        {
            line.Background = border;
            line.Width = 1;
        }
    }

    private static bool IsInsideInteractiveChild(DependencyObject current)
    {
        DependencyObject? node = current;
        while (node is not null)
        {
            if (node is Button || node is CheckBox)
            {
                return true;
            }

            node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
        }

        return false;
    }
}
