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
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadCommand.ExecuteAsync(null);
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
        if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep))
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

    private async void RemoteActionButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not WorkstationItemViewModel item)
        {
            return;
        }

        ViewModel.SelectedWorkstation = item;

        if (item.Connectivity == ConnectivityState.Stale)
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Informational,
                $"Rechecking {item.Hostname}",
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
                "RDP Restricted by Policy",
                $"{item.Hostname} is in Protected Forensic Work Mode ({item.ProtectionTooltip}).");
            return;
        }

        var reason = await WorkstationDialogHelper.PromptReasonDialogAsync(
            XamlRoot,
            title: $"Launch LAN RDP — {item.Hostname}",
            description: $"Enter the operational reason for initiating a LAN RDP session to {item.Hostname}.",
            primaryButtonText: "Check Policy");
        if (reason is null)
        {
            return;
        }

        var authResult = await ViewModel.RequestRowRdpAsync(item.DeviceId, reason);
        if (!authResult.IsSuccess || authResult.Value is null)
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Error,
                "RDP Request Rejected",
                authResult.ErrorMessage ?? "Server rejected the RDP authorization request.");
            return;
        }

        var auth = authResult.Value;
        if (!auth.Allowed || string.IsNullOrWhiteSpace(auth.ApprovedHostname))
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Warning,
                "RDP Blocked by Policy",
                auth.BlockedReason ?? "Remote access is currently blocked for this workstation.");
            return;
        }

        var confirmed = await WorkstationDialogHelper.ConfirmRdpLaunchDialogAsync(XamlRoot, auth, isAssisted: false);
        if (!confirmed)
        {
            return;
        }

        var launchResult = await Win32RdpLauncher.LaunchLanRdpAsync(auth.ApprovedHostname, auth.RdpPort);
        if (!launchResult.Launched)
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Error,
                "RDP Launch Failed",
                launchResult.ErrorMessage ?? "Unable to launch mstsc.exe.");
            return;
        }

        ViewModel.SetActionFeedback(
            InfoBarSeverity.Success,
            "LAN RDP Launched",
            $"Native mstsc.exe launched for {auth.ApprovedHostname}:{auth.RdpPort}.");
    }

    private async Task HandleRowWakeAsync(WorkstationItemViewModel item)
    {
        var reason = await WorkstationDialogHelper.PromptReasonDialogAsync(
            XamlRoot,
            title: $"Wake on LAN — {item.Hostname}",
            description: $"Note: Offline does not mean powered off. Confirm the operational reason for queueing a Wake on LAN magic packet to {item.Hostname}. Power-on is confirmed only after a fresh authenticated heartbeat arrives.",
            primaryButtonText: "Send Wake Request",
            reasonPlaceholder: "e.g. Pre-shift patching or imaging readiness",
            automationName: "Wake Request Reason Input");
        if (reason is null)
        {
            return;
        }

        var wakeResult = await ViewModel.RequestRowWakeAsync(item.DeviceId, reason);
        if (!wakeResult.IsSuccess || wakeResult.Value is null)
        {
            ViewModel.SetActionFeedback(
                InfoBarSeverity.Error,
                "Wake on LAN Request Rejected",
                wakeResult.ErrorMessage ?? "Server rejected the Wake on LAN request.");
            return;
        }

        var wake = wakeResult.Value;
        ViewModel.SetActionFeedback(
            InfoBarSeverity.Success,
            $"Wake Request {wake.State} — {item.Hostname}",
            $"Request {wake.WakeRequestId:D} queued. Pending heartbeat confirmation (RDP remains separate once online).");
    }

    private static bool IsInsideButton(DependencyObject element)
    {
        var current = element;
        while (current is not null)
        {
            if (current is Button)
            {
                return true;
            }

            current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current);
        }

        return false;
    }
}
