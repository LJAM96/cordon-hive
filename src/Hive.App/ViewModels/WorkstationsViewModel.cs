using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Devices;
using Hive.Domain.Identity;
using Hive.Domain.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public enum WorkstationSortColumn
{
    Status,
    Workstation,
    AssignedUser,
    Cpu,
    Ram,
    Gpu,
    Storage,
    Protection
}

public sealed class WorkstationItemViewModel
{
    public WorkstationItemViewModel(
        DeviceSummaryDto dto,
        bool isCompactDensity,
        bool canRequestRdp,
        bool canRequestWake)
    {
        Dto = dto;
        Connectivity = Enum.TryParse<ConnectivityState>(dto.ConnectivityState, ignoreCase: true, out var parsed)
            ? parsed
            : DeviceConnectivityEvaluator.Evaluate(dto.LastSeenUtc, DateTimeOffset.UtcNow);

        RowMinHeight = isCompactDensity ? 32.0 : 40.0;
        RowPadding = isCompactDensity ? new Thickness(8, 3, 8, 3) : new Thickness(8, 6, 8, 6);

        var asset = string.IsNullOrWhiteSpace(dto.AssetNumber) ? "Unassigned asset" : dto.AssetNumber.Trim();
        PrimaryIdentityText = asset == "Unassigned asset" ? dto.Hostname : $"{asset} · {dto.Hostname}";
        SecondaryIdentityText = asset == "Unassigned asset"
            ? $"{dto.SiteId} · {dto.DeviceId:D}"
            : $"{dto.Hostname} · {dto.SiteId}";

        EnrollmentState = string.IsNullOrWhiteSpace(dto.EnrollmentState) ? "Unknown" : dto.EnrollmentState;
        IsNonActiveEnrollment = !string.Equals(EnrollmentState, nameof(Domain.Devices.EnrollmentState.Active), StringComparison.OrdinalIgnoreCase);
        EnrollmentBadgeVisibility = IsNonActiveEnrollment ? Visibility.Visible : Visibility.Collapsed;

        AssignedUserDisplay = !string.IsNullOrWhiteSpace(dto.AssignedUserDisplayName)
            ? dto.AssignedUserDisplayName.Trim()
            : !string.IsNullOrWhiteSpace(dto.AssignedUserSid)
                ? dto.AssignedUserSid.Trim()
                : "Unassigned";
        AssignedUserTooltip = string.IsNullOrWhiteSpace(dto.AssignedUserSid)
            ? "No assigned examiner"
            : $"Assigned examiner: {AssignedUserDisplay}";

        ConnectivityText = TelemetryPresentation.GetConnectivityText(Connectivity);
        ConnectivityGlyph = TelemetryPresentation.GetConnectivityGlyph(Connectivity);
        LastSeenRelativeText = FormatHeartbeatAge(dto.LastSeenUtc);
        ConnectivityTooltip = dto.LastSeenUtc is { } seen
            ? $"{ConnectivityText} — last heartbeat {seen.ToLocalTime():g}"
            : $"{ConnectivityText} — no heartbeat recorded";
        ConnectivityAccessibilityName = $"Status: {ConnectivityText}, {LastSeenRelativeText}";

        var isOffline = Connectivity == ConnectivityState.Offline;
        IsProtected = dto.ProtectedModeActive;
        ProtectionText = isOffline && !dto.ProtectedModeActive
            ? "Unknown"
            : dto.ProtectedModeActive
                ? "Protected"
                : "Clear";
        ProtectionGlyph = isOffline && !dto.ProtectedModeActive
            ? "\uE9CE"
            : dto.ProtectedModeActive
                ? "\uE72E"
                : "\uE73E";
        ProtectionTooltip = dto.ProtectedModeActive
            ? dto.ProtectedModeReason ?? "Protected forensic workload lock active"
            : isOffline
                ? "Protection state unknown while workstation is offline (fails closed for disruptive actions)"
                : "No active protected forensic workload";

        var sampleAge = dto.TelemetrySampledAtUtc is { } sampled
            ? $"sampled {sampled.ToLocalTime():g}"
            : "timestamp unavailable";
        var volumeAge = dto.VolumesObservedAtUtc is { } volObserved
            ? $"observed {volObserved.ToLocalTime():g}"
            : "timestamp unavailable";

        var cpuClamped = isOffline ? null : TelemetrySanitizer.ClampPercent(dto.CpuPercent);
        CpuSortKey = cpuClamped;
        CpuDisplayText = cpuClamped is { } cpuVal ? $"{cpuVal:0}%" : "—";
        CpuBarValue = cpuValOrZero(cpuClamped);
        CpuBarVisibility = cpuClamped.HasValue ? Visibility.Visible : Visibility.Collapsed;
        CpuTooltip = cpuClamped is { } c
            ? $"CPU utilisation: {c:0.0}% ({sampleAge})"
            : isOffline
                ? "CPU: Unknown (workstation offline — not zero-filled)"
                : "CPU: Unknown (not reported)";
        CpuAccessibilityName = cpuClamped is { } cAcc ? $"CPU {cAcc:0} percent" : "CPU unknown";

        var ramClamped = isOffline ? null : TelemetrySanitizer.ClampPercent(dto.MemoryUsedPercent);
        RamSortKey = ramClamped;
        RamDisplayText = ramClamped is { } ramVal ? $"{ramVal:0}%" : "—";
        RamBarValue = cpuValOrZero(ramClamped);
        RamBarVisibility = ramClamped.HasValue ? Visibility.Visible : Visibility.Collapsed;
        var ramSizeDetail = dto.MemoryUsedBytes is >= 0 && dto.MemoryTotalBytes is > 0
            ? $" ({TelemetryPresentation.FormatBytes(dto.MemoryUsedBytes.Value)} / {TelemetryPresentation.FormatBytes(dto.MemoryTotalBytes.Value)})"
            : string.Empty;
        RamTooltip = ramClamped is { } r
            ? $"RAM utilisation: {r:0.0}%{ramSizeDetail} ({sampleAge})"
            : isOffline
                ? "RAM: Unknown (workstation offline — not zero-filled)"
                : "RAM: Unknown (not reported)";
        RamAccessibilityName = ramClamped is { } rAcc ? $"RAM {rAcc:0} percent{ramSizeDetail}" : "RAM unknown";

        var gpuClamped = isOffline ? null : TelemetrySanitizer.ClampPercent(dto.GpuPercent);
        GpuSortKey = gpuClamped;
        GpuDisplayText = gpuClamped is { } gpuVal ? $"{gpuVal:0}%" : "—";
        GpuBarValue = cpuValOrZero(gpuClamped);
        GpuBarVisibility = gpuClamped.HasValue ? Visibility.Visible : Visibility.Collapsed;
        GpuTooltip = gpuClamped is { } g
            ? $"Primary GPU engine utilisation: {g:0.0}% ({sampleAge})"
            : isOffline
                ? "GPU: Unknown (workstation offline — not zero-filled)"
                : "GPU: Unknown (adapter telemetry not reported)";
        GpuAccessibilityName = gpuClamped is { } gAcc ? $"GPU {gAcc:0} percent" : "GPU unknown";

        var storageClamped = isOffline ? null : TelemetrySanitizer.ClampPercent(dto.FullestVolumeUsedPercent);
        StorageSortKey = storageClamped;
        StorageDisplayText = storageClamped is { } stVal ? $"{stVal:0}%" : "—";
        StorageBarValue = cpuValOrZero(storageClamped);
        StorageBarVisibility = storageClamped.HasValue ? Visibility.Visible : Visibility.Collapsed;
        var volId = string.IsNullOrWhiteSpace(dto.FullestVolumeId) ? "Monitored volume" : dto.FullestVolumeId;
        var volCapacity = dto.FullestVolumeFreeBytes is >= 0 && dto.FullestVolumeTotalBytes is > 0
            ? $" ({TelemetryPresentation.FormatBytes(dto.FullestVolumeFreeBytes.Value)} free of {TelemetryPresentation.FormatBytes(dto.FullestVolumeTotalBytes.Value)})"
            : string.Empty;
        StorageTooltip = storageClamped is { } st
            ? $"Fullest monitored volume capacity: {volId} at {st:0.0}%{volCapacity} ({volumeAge})"
            : isOffline
                ? "Storage: Unknown (workstation offline — not zero-filled)"
                : "Storage: Unknown (no volume snapshot reported)";
        StorageAccessibilityName = storageClamped is { } stAcc
            ? $"Storage fullest volume {volId} {stAcc:0} percent"
            : "Storage capacity unknown";

        (RemoteActionLabel, RemoteActionGlyph, IsRemoteActionEnabled, RemoteActionTooltip) = Connectivity switch
        {
            ConnectivityState.Online when IsProtected => (
                "RDP (Locked)",
                "\uE72E",
                false,
                $"RDP disabled: {ProtectionTooltip}"),
            ConnectivityState.Online when !canRequestRdp => (
                "RDP",
                "\uE8AF",
                false,
                "RDP requires Administrator, Supervisor, or RemoteAccess permission in this site."),
            ConnectivityState.Online => (
                "RDP",
                "\uE8AF",
                true,
                $"Check policy and launch LAN RDP to {dto.Hostname}"),
            ConnectivityState.Offline when !canRequestWake => (
                "Wake on LAN",
                "\uE7E8",
                false,
                "Wake on LAN requires Administrator, Supervisor, or RemoteAccess permission in this site."),
            ConnectivityState.Offline => (
                "Wake on LAN",
                "\uE7E8",
                true,
                $"Send Wake on LAN magic packet for {dto.Hostname} (offline ≠ powered off)"),
            _ => (
                "Recheck",
                "\uE72C",
                true,
                "Heartbeat is stale/unknown — recheck fleet connectivity before launching RDP or Wake")
        };

        RemoteActionAccessibilityName = $"{RemoteActionLabel} for {PrimaryIdentityText}";
    }

    public DeviceSummaryDto Dto { get; }
    public Guid DeviceId => Dto.DeviceId;
    public string Hostname => Dto.Hostname;
    public string SiteId => Dto.SiteId;
    public string EnrollmentState { get; }
    public bool IsNonActiveEnrollment { get; }
    public Visibility EnrollmentBadgeVisibility { get; }
    public ConnectivityState Connectivity { get; }
    public long RowVersion => Dto.RowVersion;

    public double RowMinHeight { get; }
    public Thickness RowPadding { get; }

    public string PrimaryIdentityText { get; }
    public string SecondaryIdentityText { get; }
    public string AssignedUserDisplay { get; }
    public string AssignedUserTooltip { get; }

    public string ConnectivityText { get; }
    public string ConnectivityGlyph { get; }
    public string LastSeenRelativeText { get; }
    public string ConnectivityTooltip { get; }
    public string ConnectivityAccessibilityName { get; }

    public bool IsProtected { get; }
    public string ProtectionText { get; }
    public string ProtectionGlyph { get; }
    public string ProtectionTooltip { get; }

    public double? CpuSortKey { get; }
    public string CpuDisplayText { get; }
    public double CpuBarValue { get; }
    public Visibility CpuBarVisibility { get; }
    public string CpuTooltip { get; }
    public string CpuAccessibilityName { get; }

    public double? RamSortKey { get; }
    public string RamDisplayText { get; }
    public double RamBarValue { get; }
    public Visibility RamBarVisibility { get; }
    public string RamTooltip { get; }
    public string RamAccessibilityName { get; }

    public double? GpuSortKey { get; }
    public string GpuDisplayText { get; }
    public double GpuBarValue { get; }
    public Visibility GpuBarVisibility { get; }
    public string GpuTooltip { get; }
    public string GpuAccessibilityName { get; }

    public double? StorageSortKey { get; }
    public string StorageDisplayText { get; }
    public double StorageBarValue { get; }
    public Visibility StorageBarVisibility { get; }
    public string StorageTooltip { get; }
    public string StorageAccessibilityName { get; }

    public string RemoteActionLabel { get; }
    public string RemoteActionGlyph { get; }
    public bool IsRemoteActionEnabled { get; }
    public string RemoteActionTooltip { get; }
    public string RemoteActionAccessibilityName { get; }

    private static double cpuValOrZero(double? val) => val ?? 0.0;

    private static string FormatHeartbeatAge(DateTimeOffset? lastSeenUtc)
    {
        if (lastSeenUtc is not { } seen)
        {
            return "Never";
        }

        var age = DateTimeOffset.UtcNow - seen;
        if (age < TimeSpan.Zero || age < TimeSpan.FromMinutes(1))
        {
            return "Just now";
        }

        if (age < TimeSpan.FromHours(1))
        {
            return $"{(int)age.TotalMinutes}m ago";
        }

        if (age < TimeSpan.FromDays(1))
        {
            return $"{(int)age.TotalHours}h ago";
        }

        return seen.ToLocalTime().ToString("g");
    }
}

public sealed partial class WorkstationsViewModel : ObservableObject
{
    private const string AllSitesOption = "All sites";
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private List<DeviceSummaryDto> _allDevices = [];
    private WorkstationSortColumn _sortColumn = WorkstationSortColumn.Workstation;
    private bool _sortDescending;

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedSiteFilter { get; set; } = AllSitesOption;

    [ObservableProperty]
    public partial int SelectedStatusFilterIndex { get; set; }

    [ObservableProperty]
    public partial int SelectedProtectionFilterIndex { get; set; }

    [ObservableProperty]
    public partial bool IsCompactDensity { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "Ready";

    [ObservableProperty]
    public partial string LastRefreshedLocalText { get; set; } = "Never";

    [ObservableProperty]
    public partial WorkstationItemViewModel? SelectedWorkstation { get; set; }

    [ObservableProperty]
    public partial bool IsActionFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity ActionFeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string ActionFeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ActionFeedbackMessage { get; set; } = string.Empty;

    public ObservableCollection<WorkstationItemViewModel> FilteredWorkstations { get; } = [];
    public ObservableCollection<string> SiteFilterOptions { get; } = [AllSitesOption];

    public int TotalCount => _allDevices.Count;
    public int OnlineCount => _allDevices.Count(d => ParseConnectivity(d) == ConnectivityState.Online);
    public int StaleCount => _allDevices.Count(d => ParseConnectivity(d) == ConnectivityState.Stale);
    public int OfflineCount => _allDevices.Count(d => ParseConnectivity(d) == ConnectivityState.Offline);
    public int ProtectedCount => _allDevices.Count(d => d.ProtectedModeActive);

    public string FilteredCountSummaryText => FilteredWorkstations.Count == _allDevices.Count
        ? $"Showing {_allDevices.Count} enrolled workstation(s) (including offline)."
        : $"Showing {FilteredWorkstations.Count} of {_allDevices.Count} enrolled workstation(s).";

    public WorkstationsViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilterAndSort();

    partial void OnSelectedSiteFilterChanged(string value) => ApplyFilterAndSort();

    partial void OnSelectedStatusFilterIndexChanged(int value) => ApplyFilterAndSort();

    partial void OnSelectedProtectionFilterIndexChanged(int value) => ApplyFilterAndSort();

    partial void OnIsCompactDensityChanged(bool value) => ApplyFilterAndSort();

    public void SortBy(WorkstationSortColumn column)
    {
        if (_sortColumn == column)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortColumn = column;
            _sortDescending = column is WorkstationSortColumn.Cpu or WorkstationSortColumn.Ram or WorkstationSortColumn.Gpu or WorkstationSortColumn.Storage;
        }

        ApplyFilterAndSort();
    }

    public void SetActionFeedback(InfoBarSeverity severity, string title, string message)
    {
        ActionFeedbackSeverity = severity;
        ActionFeedbackTitle = title;
        ActionFeedbackMessage = message;
        IsActionFeedbackOpen = true;
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!_mainViewModel.CanNavigateTo(MainViewModel.PageKeys.Workstations))
        {
            StatusMessage = "Access restricted: Supervisor, Administrator, or Auditor role required.";
            return;
        }

        IsLoading = true;
        StatusMessage = "Loading workstations...";

        try
        {
            var result = await _apiClient.GetWorkstationsAsync();
            LastRefreshedLocalText = $"Updated {DateTimeOffset.Now:g}";

            if (!result.IsSuccess || result.Value is null)
            {
                _allDevices = [];
                RebuildSiteOptions();
                ApplyFilterAndSort();
                StatusMessage = result.ErrorMessage ?? "Unable to load workstations.";

                if (result.ErrorKind == ApiErrorKind.Forbidden)
                {
                    _mainViewModel.ReportBanner(
                        ConnectivityBannerState.PermissionDenied,
                        "Workstations Access Denied",
                        StatusMessage);
                }
                else if (result.ErrorKind == ApiErrorKind.Unauthorized)
                {
                    _mainViewModel.ReportBanner(
                        ConnectivityBannerState.AuthError,
                        "Authentication Required",
                        StatusMessage);
                }
                else
                {
                    _mainViewModel.ReportBanner(
                        ConnectivityBannerState.Offline,
                        "Workstations Unavailable",
                        StatusMessage);
                }
                return;
            }

            _allDevices = [.. result.Value];
            RebuildSiteOptions();
            ApplyFilterAndSort();
            StatusMessage = $"Loaded {_allDevices.Count} enrolled workstation(s).";
        }
        finally
        {
            IsLoading = false;
            NotifyCountsChanged();
        }
    }

    public Task<ApiResult<RdpAuthorizationResponse>> RequestRowRdpAsync(
        Guid deviceId,
        string reason,
        CancellationToken cancellationToken = default) =>
        _apiClient.RequestRdpAsync(deviceId, new RdpRequest(reason.Trim(), UseEscrowedCredential: false), cancellationToken);

    public Task<ApiResult<WakeRequestDto>> RequestRowWakeAsync(
        Guid deviceId,
        string reason,
        CancellationToken cancellationToken = default) =>
        _apiClient.RequestWakeAsync(deviceId, new CreateWakeRequest(reason.Trim()), cancellationToken);

    private void RebuildSiteOptions()
    {
        var previous = string.IsNullOrWhiteSpace(SelectedSiteFilter) ? AllSitesOption : SelectedSiteFilter;
        var sites = _allDevices
            .Select(d => d.SiteId)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        SiteFilterOptions.Clear();
        SiteFilterOptions.Add(AllSitesOption);
        foreach (var site in sites)
        {
            SiteFilterOptions.Add(site);
        }

        SelectedSiteFilter = SiteFilterOptions.Contains(previous) ? previous : AllSitesOption;
    }

    private void ApplyFilterAndSort()
    {
        var actor = BuildCurrentActor();
        var query = SearchQuery?.Trim() ?? string.Empty;
        var siteFilter = string.IsNullOrWhiteSpace(SelectedSiteFilter) || SelectedSiteFilter == AllSitesOption
            ? null
            : SelectedSiteFilter;

        var items = new List<WorkstationItemViewModel>(_allDevices.Count);
        foreach (var d in _allDevices)
        {
            if (siteFilter is not null && !string.Equals(d.SiteId, siteFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var canRdp = actor is not null && ScopeAuthorizationService.CanRequestRdp(actor, d.SiteId);
            var canWake = actor is not null && ScopeAuthorizationService.CanRequestWake(actor, d.SiteId);
            var item = new WorkstationItemViewModel(d, IsCompactDensity, canRdp, canWake);

            if (SelectedStatusFilterIndex == 1 && item.Connectivity != ConnectivityState.Online)
            {
                continue;
            }
            if (SelectedStatusFilterIndex == 2 && item.Connectivity != ConnectivityState.Stale)
            {
                continue;
            }
            if (SelectedStatusFilterIndex == 3 && item.Connectivity != ConnectivityState.Offline)
            {
                continue;
            }

            if (SelectedProtectionFilterIndex == 1 && !item.IsProtected)
            {
                continue;
            }
            if (SelectedProtectionFilterIndex == 2 && item.IsProtected)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(query) &&
                !item.PrimaryIdentityText.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Hostname.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.AssignedUserDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.SiteId.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            items.Add(item);
        }

        IEnumerable<WorkstationItemViewModel> sorted = _sortColumn switch
        {
            WorkstationSortColumn.Status => _sortDescending
                ? items.OrderByDescending(i => i.Connectivity).ThenBy(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(i => i.Connectivity).ThenBy(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase),
            WorkstationSortColumn.AssignedUser => _sortDescending
                ? items.OrderByDescending(i => i.AssignedUserDisplay, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(i => i.AssignedUserDisplay, StringComparer.OrdinalIgnoreCase),
            WorkstationSortColumn.Cpu => SortNullableMetric(items, i => i.CpuSortKey, _sortDescending),
            WorkstationSortColumn.Ram => SortNullableMetric(items, i => i.RamSortKey, _sortDescending),
            WorkstationSortColumn.Gpu => SortNullableMetric(items, i => i.GpuSortKey, _sortDescending),
            WorkstationSortColumn.Storage => SortNullableMetric(items, i => i.StorageSortKey, _sortDescending),
            WorkstationSortColumn.Protection => _sortDescending
                ? items.OrderByDescending(i => i.IsProtected).ThenBy(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(i => i.IsProtected).ThenBy(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase),
            _ => _sortDescending
                ? items.OrderByDescending(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase)
        };

        var selectedId = SelectedWorkstation?.DeviceId;
        FilteredWorkstations.Clear();
        WorkstationItemViewModel? restoredSelection = null;

        foreach (var vm in sorted)
        {
            FilteredWorkstations.Add(vm);
            if (selectedId == vm.DeviceId)
            {
                restoredSelection = vm;
            }
        }

        SelectedWorkstation = restoredSelection;
        NotifyCountsChanged();
    }

    private static IEnumerable<WorkstationItemViewModel> SortNullableMetric(
        IEnumerable<WorkstationItemViewModel> items,
        Func<WorkstationItemViewModel, double?> selector,
        bool descending)
    {
        // Always keep unknown/null values below known measurements.
        return descending
            ? items.OrderBy(i => selector(i) is null ? 1 : 0)
                   .ThenByDescending(i => selector(i) ?? double.MinValue)
                   .ThenBy(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase)
            : items.OrderBy(i => selector(i) is null ? 1 : 0)
                   .ThenBy(i => selector(i) ?? double.MaxValue)
                   .ThenBy(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase);
    }

    private ActorIdentity? BuildCurrentActor()
    {
        var me = _mainViewModel.CurrentUser;
        if (me is null || !_mainViewModel.IsSignedIn)
        {
            return null;
        }

        var roles = new HashSet<HiveRole>();
        foreach (var raw in me.Roles)
        {
            if (Enum.TryParse<HiveRole>(raw, ignoreCase: true, out var parsed))
            {
                roles.Add(parsed);
            }
        }

        return new ActorIdentity(
            UserSid: me.UserSid,
            DisplayName: me.DisplayName,
            Roles: roles,
            AllowedSiteIds: new HashSet<string>(me.AllowedSiteIds, StringComparer.OrdinalIgnoreCase),
            AllSitesAccess: me.AllSitesAccess,
            IsDevice: false,
            DeviceId: null);
    }

    private void NotifyCountsChanged()
    {
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(OnlineCount));
        OnPropertyChanged(nameof(StaleCount));
        OnPropertyChanged(nameof(OfflineCount));
        OnPropertyChanged(nameof(ProtectedCount));
        OnPropertyChanged(nameof(FilteredCountSummaryText));
    }

    private static ConnectivityState ParseConnectivity(DeviceSummaryDto dto) =>
        Enum.TryParse<ConnectivityState>(dto.ConnectivityState, ignoreCase: true, out var parsed)
            ? parsed
            : DeviceConnectivityEvaluator.Evaluate(dto.LastSeenUtc, DateTimeOffset.UtcNow);
}
