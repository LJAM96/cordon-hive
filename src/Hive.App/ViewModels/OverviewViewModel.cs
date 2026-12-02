using Cordon.Shared.Windows;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cordon.UI.Controls;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml;

namespace Hive.App.ViewModels;

public sealed record OverviewAttentionItem(
    string SeverityLabel,
    string Glyph,
    UiTone Tone,
    string Title,
    string Detail,
    string TargetPageKey,
    Guid? TargetDeviceId = null);

public sealed partial class OverviewViewModel : ObservableObject, IAuthStateResettable
{
    private readonly HiveApiClient _apiClient;
    private readonly LocalAgentIpcClient _ipcClient;
    private readonly MainViewModel _mainViewModel;
    private readonly AppSettings _settings;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool HasLoadedOnce { get; set; }

    [ObservableProperty]
    public partial string StatusBannerText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LastRefreshedLocalText { get; set; } = "Not yet refreshed";

    [ObservableProperty]
    public partial bool IsSupervisorView { get; set; }

    [ObservableProperty]
    public partial bool IsExaminerView { get; set; }

    // Supervisor KPIs
    [ObservableProperty]
    public partial string EnrolledValue { get; set; } = "—";

    [ObservableProperty]
    public partial string EnrolledDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConnectivitySummaryValue { get; set; } = "—";

    [ObservableProperty]
    public partial string ConnectivityDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProtectedValue { get; set; } = "—";

    [ObservableProperty]
    public partial string ProtectedDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial UiTone ProtectedTone { get; set; } = UiTone.Neutral;

    [ObservableProperty]
    public partial string ComplianceValue { get; set; } = "—";

    [ObservableProperty]
    public partial string ComplianceDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial UiTone ComplianceTone { get; set; } = UiTone.Neutral;

    [ObservableProperty]
    public partial string StorageWarningsValue { get; set; } = "—";

    [ObservableProperty]
    public partial string StorageWarningsDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial UiTone StorageWarningsTone { get; set; } = UiTone.Healthy;

    [ObservableProperty]
    public partial string AlertsTicketsValue { get; set; } = "—";

    [ObservableProperty]
    public partial string AlertsTicketsDetail { get; set; } = string.Empty;

    // Resource trend values for spark charts (nullable series, never offline zero-filled)
    [ObservableProperty]
    public partial IReadOnlyList<double?> CpuTrendValues { get; set; } = Array.Empty<double?>();

    [ObservableProperty]
    public partial IReadOnlyList<double?> RamTrendValues { get; set; } = Array.Empty<double?>();

    [ObservableProperty]
    public partial string TrendRangeLabel { get; set; } = "Authoritative scoped snapshot";

    // Examiner-specific local workstation fields
    [ObservableProperty]
    public partial string ExaminerHostLabel { get; set; } = "Local workstation";

    [ObservableProperty]
    public partial string ExaminerConnectivityLabel { get; set; } = "Unknown";

    [ObservableProperty]
    public partial string ExaminerProtectionLabel { get; set; } = "Checking";

    [ObservableProperty]
    public partial UiTone ExaminerProtectionTone { get; set; } = UiTone.Neutral;

    [ObservableProperty]
    public partial string ExaminerProtectionDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ExaminerCpuValue { get; set; } = "—";

    [ObservableProperty]
    public partial string ExaminerRamValue { get; set; } = "—";

    [ObservableProperty]
    public partial string ExaminerActionsValue { get; set; } = "—";

    public bool ReduceMotion => AppThemeService.IsReducedMotionEffective(_settings);

    // The skeleton is for the first load only. Background refreshes (realtime hints fire on every agent heartbeat)
    // update the existing dashboard in place instead of collapsing it, which read as constant flashing.
    private bool IsInitialLoad => IsLoading && !HasLoadedOnce;
    public Visibility LoadingVisibility => IsInitialLoad ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SupervisorVisibility => !IsInitialLoad && IsSupervisorView ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ExaminerVisibility => !IsInitialLoad && IsExaminerView ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UnauthenticatedEmptyVisibility => !IsInitialLoad && !IsSupervisorView && !IsExaminerView ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyAttentionVisibility => AttentionItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public ObservableCollection<OverviewAttentionItem> AttentionItems { get; } = [];

    public OverviewViewModel(
        HiveApiClient apiClient,
        LocalAgentIpcClient ipcClient,
        MainViewModel mainViewModel,
        AppSettings settings)
    {
        _apiClient = apiClient;
        _ipcClient = ipcClient;
        _mainViewModel = mainViewModel;
        _settings = settings;
    }

    public void ClearSensitiveState()
    {
        AttentionItems.Clear();
        CpuTrendValues = Array.Empty<double?>();
        RamTrendValues = Array.Empty<double?>();
        EnrolledValue = "—";
        ConnectivitySummaryValue = "—";
        ProtectedValue = "—";
        ComplianceValue = "—";
        StorageWarningsValue = "—";
        AlertsTicketsValue = "—";
        ExaminerHostLabel = "Not signed in";
        ExaminerConnectivityLabel = "Unknown";
        ExaminerProtectionLabel = "Unknown";
        ExaminerProtectionTone = UiTone.Neutral;
        ExaminerCpuValue = "—";
        ExaminerRamValue = "—";
        ExaminerActionsValue = "—";
        IsSupervisorView = false;
        IsExaminerView = false;
        HasLoadedOnce = false;
        NotifyVisibilities();
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!_mainViewModel.IsSignedIn)
        {
            ClearSensitiveState();
            return;
        }

        IsLoading = true;
        NotifyVisibilities();
        try
        {
            var siteFilter = _mainViewModel.ActiveSiteFilter;
            var isSup = _mainViewModel.HasSupervisorScope;
            IsSupervisorView = isSup;
            IsExaminerView = !isSup;

            var notificationsTask = _apiClient.SyncMyNotificationsAsync(cursor: null);
            var ticketsTask = _apiClient.GetSupportTicketsAsync(siteId: siteFilter);

            if (isSup)
            {
                await LoadSupervisorAsync(siteFilter, notificationsTask, ticketsTask);
            }
            else
            {
                await LoadExaminerAsync(notificationsTask, ticketsTask);
            }

            LastRefreshedLocalText = $"Updated {DateTimeOffset.Now:g}";
            HasLoadedOnce = true;
        }
        finally
        {
            IsLoading = false;
            NotifyVisibilities();
        }
    }

    private async Task LoadSupervisorAsync(
        string? siteFilter,
        Task<ApiResult<NotificationSyncResponse>> notificationsTask,
        Task<ApiResult<IReadOnlyList<SupportTicketDto>>> ticketsTask)
    {
        var devicesTask = _apiClient.GetWorkstationsAsync();
        var complianceTask = _apiClient.GetFleetComplianceAsync(siteId: siteFilter);
        await Task.WhenAll(devicesTask, complianceTask, notificationsTask, ticketsTask);

        var rawDevices = devicesTask.Result.IsSuccess && devicesTask.Result.Value is not null
            ? devicesTask.Result.Value
            : Array.Empty<DeviceSummaryDto>();

        if (devicesTask.Result.IsSuccess && devicesTask.Result.Value is not null)
        {
            _mainViewModel.UpdateSearchIndexWorkstations(rawDevices);
        }

        var devices = string.IsNullOrWhiteSpace(siteFilter)
            ? rawDevices
            : rawDevices.Where(d => string.Equals(d.SiteId, siteFilter, StringComparison.OrdinalIgnoreCase)).ToArray();

        var online = devices.Count(d => string.Equals(d.ConnectivityState, "Online", StringComparison.OrdinalIgnoreCase));
        var stale = devices.Count(d => string.Equals(d.ConnectivityState, "Stale", StringComparison.OrdinalIgnoreCase));
        var offline = devices.Count(d => string.Equals(d.ConnectivityState, "Offline", StringComparison.OrdinalIgnoreCase));
        var protectedCount = devices.Count(d => d.ProtectedModeActive);

        EnrolledValue = devices.Count.ToString();
        EnrolledDetail = string.IsNullOrWhiteSpace(siteFilter) ? "All authorized sites" : $"Site {siteFilter}";

        ConnectivitySummaryValue = $"{online} / {devices.Count}";
        ConnectivityDetail = $"{online} online · {stale} stale · {offline} offline";

        ProtectedValue = protectedCount.ToString();
        ProtectedDetail = protectedCount > 0 ? "Active forensic workload locks" : "No active locks reported";
        ProtectedTone = protectedCount > 0 ? UiTone.Warning : UiTone.Healthy;

        var warnPct = _settings.UiPreferences.StorageWarningPercent;
        var critPct = _settings.UiPreferences.StorageCriticalPercent;
        var warnDevices = devices.Where(d => d.FullestVolumeUsedPercent is >= 0 && d.FullestVolumeUsedPercent.Value >= warnPct).ToList();
        var critCount = warnDevices.Count(d => d.FullestVolumeUsedPercent >= critPct);
        StorageWarningsValue = warnDevices.Count.ToString();
        StorageWarningsDetail = warnDevices.Count == 0
            ? $"Threshold ≥ {warnPct:0}%"
            : $"{critCount} critical (≥{critPct:0}%)";
        StorageWarningsTone = critCount > 0 ? UiTone.Critical : warnDevices.Count > 0 ? UiTone.Warning : UiTone.Healthy;

        if (complianceTask.Result.IsSuccess && complianceTask.Result.Value is { Count: > 0 } compList)
        {
            var totalProducts = compList.Sum(c => c.Products.Count);
            var compliantProducts = compList.Sum(c => c.CompliantCount + c.ExemptCount);
            var outdatedDevices = compList.Count(c => c.UpdateRequiredCount > 0);
            if (totalProducts > 0)
            {
                var pct = Math.Round(compliantProducts * 100.0 / totalProducts, 0);
                ComplianceValue = $"{pct:0}%";
                ComplianceDetail = $"{outdatedDevices} device(s) update required";
                ComplianceTone = outdatedDevices > 0 ? UiTone.Warning : UiTone.Healthy;
            }
            else
            {
                ComplianceValue = "—";
                ComplianceDetail = "No managed products evaluated";
                ComplianceTone = UiTone.Neutral;
            }
        }
        else
        {
            ComplianceValue = "—";
            ComplianceDetail = "Compliance summary unavailable";
            ComplianceTone = UiTone.Neutral;
        }

        var unresolved = 0;
        if (notificationsTask.Result.IsSuccess && notificationsTask.Result.Value is not null)
        {
            unresolved = notificationsTask.Result.Value.Items.Count(n => n.IsActionableUnresolved && n.CompletedAtUtc is null);
            _mainViewModel.UnresolvedNotificationCount = unresolved;
        }

        var openTickets = 0;
        var highTickets = 0;
        if (ticketsTask.Result.IsSuccess && ticketsTask.Result.Value is not null)
        {
            var openList = ticketsTask.Result.Value
                .Where(t => !string.Equals(t.Status, "Resolved", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(t.Status, "Closed", StringComparison.OrdinalIgnoreCase))
                .ToList();
            openTickets = openList.Count;
            highTickets = openList.Count(t => string.Equals(t.Severity, "Critical", StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(t.Severity, "High", StringComparison.OrdinalIgnoreCase));
        }

        AlertsTicketsValue = $"{unresolved} / {openTickets}";
        AlertsTicketsDetail = $"{unresolved} unresolved alerts · {openTickets} open tickets";

        // Resource trend: fetch up to 60 recent samples from the highest-load or first online workstation so we show real time series with genuine gaps
        var leadOnline = devices
            .Where(d => string.Equals(d.ConnectivityState, "Online", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.CpuPercent ?? -1)
            .FirstOrDefault();

        if (leadOnline is not null)
        {
            var telRes = await _apiClient.GetWorkstationTelemetryAsync(leadOnline.DeviceId, 40);
            if (telRes.IsSuccess && telRes.Value is not null && telRes.Value.RecentSamples.Count > 0)
            {
                var ordered = telRes.Value.RecentSamples.OrderBy(s => s.SampledAtUtc).TakeLast(40).ToList();
                CpuTrendValues = ordered.Select(s => s.CpuPercent).ToArray();
                RamTrendValues = ordered.Select(s => s.MemoryUsedPercent).ToArray();
                TrendRangeLabel = $"{leadOnline.Hostname} · recent {ordered.Count} telemetry samples";
            }
            else
            {
                CpuTrendValues = Array.Empty<double?>();
                RamTrendValues = Array.Empty<double?>();
                TrendRangeLabel = "No recent samples recorded";
            }
        }
        else
        {
            CpuTrendValues = Array.Empty<double?>();
            RamTrendValues = Array.Empty<double?>();
            TrendRangeLabel = "No online workstations reporting";
        }

        // Requires Attention Queue (reconciled in place so unchanged rows are not re-created on every refresh)
        var attention = new List<OverviewAttentionItem>();
        foreach (var d in warnDevices.OrderByDescending(x => x.FullestVolumeUsedPercent).Take(4))
        {
            var isCrit = d.FullestVolumeUsedPercent >= critPct;
            attention.Add(new OverviewAttentionItem(
                isCrit ? "Critical" : "Warning",
                "\uEDA2",
                isCrit ? UiTone.Critical : UiTone.Warning,
                $"Storage warning: {d.Hostname} ({d.FullestVolumeId ?? "volume"}) at {d.FullestVolumeUsedPercent:0.#}%",
                $"Threshold {warnPct:0}% exceeded · click to open machine storage",
                MainViewModel.PageKeys.WorkstationDetail,
                d.DeviceId));
        }

        foreach (var d in devices.Where(x => string.Equals(x.ConnectivityState, "Stale", StringComparison.OrdinalIgnoreCase)).Take(3))
        {
            attention.Add(new OverviewAttentionItem(
                "Stale",
                "\uE7BA",
                UiTone.Warning,
                $"Stale heartbeat: {d.Hostname}",
                $"Last seen {TelemetryPresentation.FormatRelativeAge(d.LastSeenUtc)}",
                MainViewModel.PageKeys.WorkstationDetail,
                d.DeviceId));
        }

        if (unresolved > 0)
        {
            attention.Add(new OverviewAttentionItem(
                "Action",
                "\uEA8F",
                UiTone.Accent,
                $"{unresolved} notification(s) require action",
                "Open Notifications to review, acknowledge, or complete",
                MainViewModel.PageKeys.Notifications));
        }

        if (highTickets > 0)
        {
            attention.Add(new OverviewAttentionItem(
                "Support",
                "\uE8F2",
                UiTone.Critical,
                $"{highTickets} high/critical priority support ticket(s)",
                "Open Support queue to triage",
                MainViewModel.PageKeys.Support));
        }

        AttentionItems.ReconcileTo(attention);

        StatusBannerText = devicesTask.Result.IsSuccess
            ? string.Empty
            : devicesTask.Result.ErrorMessage ?? "Some overview metrics could not be loaded.";
    }

    private async Task LoadExaminerAsync(
        Task<ApiResult<NotificationSyncResponse>> notificationsTask,
        Task<ApiResult<IReadOnlyList<SupportTicketDto>>> ticketsTask)
    {
        var myDevicesTask = _apiClient.GetMyWorkstationsAsync();
        var ipcTask = _ipcClient.GetStatusAsync();
        await Task.WhenAll(myDevicesTask, ipcTask, notificationsTask, ticketsTask);

        var myDevices = myDevicesTask.Result.IsSuccess && myDevicesTask.Result.Value is not null
            ? myDevicesTask.Result.Value
            : Array.Empty<DeviceSummaryDto>();

        var primary = myDevices.FirstOrDefault();
        var ipc = ipcTask.Result;

        if (ipc.IsAvailable && ipc.Value is { } ipcStatus)
        {
            ExaminerHostLabel = primary?.Hostname ?? Environment.MachineName;
            ExaminerConnectivityLabel = ipcStatus.ConnectivityState;
            ExaminerProtectionLabel = ipcStatus.ProtectedModeActive ? "Protected" : "Clear";
            ExaminerProtectionTone = ipcStatus.ProtectedModeActive ? UiTone.Warning : UiTone.Healthy;
            ExaminerProtectionDetail = ipcStatus.ProtectedModeActive
                ? "Protected forensic work mode active on local workstation"
                : "No local lock active";
        }
        else if (primary is not null)
        {
            ExaminerHostLabel = primary.Hostname;
            ExaminerConnectivityLabel = primary.ConnectivityState;
            ExaminerProtectionLabel = primary.ProtectedModeActive ? "Protected" : "Clear";
            ExaminerProtectionTone = primary.ProtectedModeActive ? UiTone.Warning : UiTone.Healthy;
            ExaminerProtectionDetail = primary.ProtectedModeReason ?? "Reported via LAN server";
        }
        else
        {
            ExaminerHostLabel = Environment.MachineName;
            ExaminerConnectivityLabel = "Unassigned / IPC offline";
            ExaminerProtectionLabel = "Unknown (fail-closed)";
            ExaminerProtectionTone = UiTone.Warning;
            ExaminerProtectionDetail = "Local agent IPC unavailable";
        }

        ExaminerCpuValue = TelemetryPresentation.FormatPercent(primary?.CpuPercent);
        ExaminerRamValue = TelemetryPresentation.FormatPercent(primary?.MemoryUsedPercent);

        if (primary is not null && string.Equals(primary.ConnectivityState, "Online", StringComparison.OrdinalIgnoreCase))
        {
            var telRes = await _apiClient.GetWorkstationTelemetryAsync(primary.DeviceId, 40);
            if (telRes.IsSuccess && telRes.Value is not null && telRes.Value.RecentSamples.Count > 0)
            {
                var ordered = telRes.Value.RecentSamples.OrderBy(s => s.SampledAtUtc).TakeLast(40).ToList();
                CpuTrendValues = ordered.Select(s => s.CpuPercent).ToArray();
                RamTrendValues = ordered.Select(s => s.MemoryUsedPercent).ToArray();
                TrendRangeLabel = $"{primary.Hostname} · recent {ordered.Count} samples";
            }
        }

        var unresolved = notificationsTask.Result.IsSuccess && notificationsTask.Result.Value is not null
            ? notificationsTask.Result.Value.Items.Count(n => n.IsActionableUnresolved && n.CompletedAtUtc is null)
            : 0;
        _mainViewModel.UnresolvedNotificationCount = unresolved;

        var openTickets = ticketsTask.Result.IsSuccess && ticketsTask.Result.Value is not null
            ? ticketsTask.Result.Value.Count(t => !string.Equals(t.Status, "Closed", StringComparison.OrdinalIgnoreCase) && !string.Equals(t.Status, "Resolved", StringComparison.OrdinalIgnoreCase))
            : 0;
        ExaminerActionsValue = $"{unresolved} alerts · {openTickets} tickets";

        var attention = new List<OverviewAttentionItem>();
        if (unresolved > 0)
        {
            attention.Add(new OverviewAttentionItem(
                "Action",
                "\uEA8F",
                UiTone.Accent,
                $"{unresolved} notification(s) require action",
                "Open Notifications to review and complete",
                MainViewModel.PageKeys.Notifications));
        }

        if (ipc.IsAvailable && ipc.Value is { PendingQueueCount: > 0 } ipcQueue)
        {
            attention.Add(new OverviewAttentionItem(
                "Queue",
                "\uE896",
                UiTone.Warning,
                $"{ipcQueue.PendingQueueCount} local agent telemetry/event item(s) queued",
                "Drains automatically when LAN server connectivity resumes",
                MainViewModel.PageKeys.Resources));
        }

        AttentionItems.ReconcileTo(attention);
    }

    private void NotifyVisibilities()
    {
        OnPropertyChanged(nameof(LoadingVisibility));
        OnPropertyChanged(nameof(SupervisorVisibility));
        OnPropertyChanged(nameof(ExaminerVisibility));
        OnPropertyChanged(nameof(UnauthenticatedEmptyVisibility));
        OnPropertyChanged(nameof(EmptyAttentionVisibility));
    }
}
