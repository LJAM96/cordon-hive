using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cordon.Shared.Windows;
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
    LastSeen,
    AssignedUser,
    Cpu,
    Ram,
    Gpu,
    Storage,
    Protection
}

public sealed partial class WorkstationColumnWidths : ObservableObject
{
    public const double DefaultWorkstation = 210;
    public const double DefaultStatus = 125;
    public const double DefaultAssignedUser = 140;
    public const double DefaultCpu = 78;
    public const double DefaultRam = 78;
    public const double DefaultGpu = 78;
    public const double DefaultStorage = 88;
    public const double DefaultProtection = 110;

    [ObservableProperty]
    public partial double Workstation { get; set; } = DefaultWorkstation;

    [ObservableProperty]
    public partial double Status { get; set; } = DefaultStatus;

    [ObservableProperty]
    public partial double AssignedUser { get; set; } = DefaultAssignedUser;

    [ObservableProperty]
    public partial double Cpu { get; set; } = DefaultCpu;

    [ObservableProperty]
    public partial double Ram { get; set; } = DefaultRam;

    [ObservableProperty]
    public partial double Gpu { get; set; } = DefaultGpu;

    [ObservableProperty]
    public partial double Storage { get; set; } = DefaultStorage;

    [ObservableProperty]
    public partial double Protection { get; set; } = DefaultProtection;

    public double GetWidth(string columnKey) => columnKey switch
    {
        "Workstation" => Workstation,
        "Status" => Status,
        "AssignedUser" => AssignedUser,
        "Cpu" => Cpu,
        "Ram" => Ram,
        "Gpu" => Gpu,
        "Storage" => Storage,
        "Protection" => Protection,
        _ => 100
    };

    public void SetWidth(string columnKey, double width)
    {
        switch (columnKey)
        {
            case "Workstation":
                Workstation = Math.Clamp(width, 140, 380);
                break;
            case "Status":
                Status = Math.Clamp(width, 95, 220);
                break;
            case "AssignedUser":
                AssignedUser = Math.Clamp(width, 100, 260);
                break;
            case "Cpu":
                Cpu = Math.Clamp(width, 64, 150);
                break;
            case "Ram":
                Ram = Math.Clamp(width, 64, 150);
                break;
            case "Gpu":
                Gpu = Math.Clamp(width, 64, 150);
                break;
            case "Storage":
                Storage = Math.Clamp(width, 76, 180);
                break;
            case "Protection":
                Protection = Math.Clamp(width, 88, 200);
                break;
        }
    }

    public void Reset(string columnKey)
    {
        switch (columnKey)
        {
            case "Workstation":
                Workstation = DefaultWorkstation;
                break;
            case "Status":
                Status = DefaultStatus;
                break;
            case "AssignedUser":
                AssignedUser = DefaultAssignedUser;
                break;
            case "Cpu":
                Cpu = DefaultCpu;
                break;
            case "Ram":
                Ram = DefaultRam;
                break;
            case "Gpu":
                Gpu = DefaultGpu;
                break;
            case "Storage":
                Storage = DefaultStorage;
                break;
            case "Protection":
                Protection = DefaultProtection;
                break;
        }
    }
}

public sealed partial class WorkstationItemViewModel : ObservableObject
{
    public WorkstationItemViewModel(
        DeviceSummaryDto dto,
        bool isCompactDensity,
        bool canRequestRdp,
        bool canRequestWake,
        double storageWarningPercent,
        double storageCriticalPercent,
        bool isSelectedForBulk = false,
        Visibility assignedUserVisibility = Visibility.Visible,
        Visibility cpuVisibility = Visibility.Visible,
        Visibility ramVisibility = Visibility.Visible,
        Visibility gpuVisibility = Visibility.Visible,
        Visibility storageVisibility = Visibility.Visible,
        Visibility protectionVisibility = Visibility.Visible,
        WorkstationColumnWidths? columnWidths = null)
    {
        Dto = dto;
        IsSelectedForBulk = isSelectedForBulk;
        AssignedUserVisibility = assignedUserVisibility;
        CpuVisibility = cpuVisibility;
        RamVisibility = ramVisibility;
        GpuVisibility = gpuVisibility;
        StorageVisibility = storageVisibility;
        ProtectionVisibility = protectionVisibility;
        Connectivity = Enum.TryParse<ConnectivityState>(dto.ConnectivityState, ignoreCase: true, out var parsed)
            ? parsed
            : DeviceConnectivityEvaluator.Evaluate(dto.LastSeenUtc, DateTimeOffset.UtcNow);

        RowMinHeight = isCompactDensity ? 32.0 : 40.0;
        RowPadding = isCompactDensity ? new Thickness(8, 3, 8, 3) : new Thickness(8, 6, 8, 6);

        var asset = string.IsNullOrWhiteSpace(dto.AssetNumber) ? "Unassigned asset" : dto.AssetNumber.Trim();
        var hasAlias = !string.IsNullOrWhiteSpace(dto.Alias);
        PrimaryIdentityText = asset == "Unassigned asset" ? dto.DisplayName : $"{asset} · {dto.DisplayName}";
        SecondaryIdentityText = asset == "Unassigned asset"
            ? (hasAlias ? $"{dto.Hostname} · {dto.SiteId}" : $"{dto.SiteId} · {dto.DeviceId:D}")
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
        IsProtectionUnknown = isOffline && !dto.ProtectedModeActive;
        ProtectionText = IsProtectionUnknown
            ? "Unknown"
            : dto.ProtectedModeActive
                ? "Protected"
                : "Clear";
        ProtectionGlyph = IsProtectionUnknown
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
        var staleSuffix = Connectivity == ConnectivityState.Stale ? " [last-known · stale]" : string.Empty;

        var cpuClamped = isOffline ? null : TelemetrySanitizer.ClampPercent(dto.CpuPercent);
        CpuSortKey = cpuClamped;
        CpuDisplayText = cpuClamped is { } cpuVal ? $"{cpuVal:0}%" : "—";
        CpuBarValue = cpuClamped ?? 0.0;
        CpuBarVisibility = cpuClamped.HasValue ? Visibility.Visible : Visibility.Collapsed;
        CpuTooltip = cpuClamped is { } c
            ? $"CPU utilisation: {c:0.0}% ({sampleAge}){staleSuffix}"
            : isOffline
                ? "CPU: Unknown (workstation offline — not zero-filled)"
                : "CPU: Unknown (not reported)";
        CpuAccessibilityName = cpuClamped is { } cAcc ? $"CPU {cAcc:0} percent{staleSuffix}" : "CPU unknown";

        var ramClamped = isOffline ? null : TelemetrySanitizer.ClampPercent(dto.MemoryUsedPercent);
        RamSortKey = ramClamped;
        RamDisplayText = ramClamped is { } ramVal ? $"{ramVal:0}%" : "—";
        RamBarValue = ramClamped ?? 0.0;
        RamBarVisibility = ramClamped.HasValue ? Visibility.Visible : Visibility.Collapsed;
        var ramSizeDetail = dto.MemoryUsedBytes is >= 0 && dto.MemoryTotalBytes is > 0
            ? $" ({TelemetryPresentation.FormatBytes(dto.MemoryUsedBytes.Value)} / {TelemetryPresentation.FormatBytes(dto.MemoryTotalBytes.Value)})"
            : string.Empty;
        RamTooltip = ramClamped is { } r
            ? $"RAM utilisation: {r:0.0}%{ramSizeDetail} ({sampleAge}){staleSuffix}"
            : isOffline
                ? "RAM: Unknown (workstation offline — not zero-filled)"
                : "RAM: Unknown (not reported)";
        RamAccessibilityName = ramClamped is { } rAcc ? $"RAM {rAcc:0} percent{ramSizeDetail}{staleSuffix}" : "RAM unknown";

        var gpuClamped = isOffline ? null : TelemetrySanitizer.ClampPercent(dto.GpuPercent);
        GpuSortKey = gpuClamped;
        GpuDisplayText = gpuClamped is { } gpuVal ? $"{gpuVal:0}%" : "—";
        GpuBarValue = gpuClamped ?? 0.0;
        GpuBarVisibility = gpuClamped.HasValue ? Visibility.Visible : Visibility.Collapsed;
        GpuTooltip = gpuClamped is { } g
            ? $"GPU compute/3D engine utilisation: {g:0.0}% ({sampleAge}){staleSuffix}"
            : isOffline
                ? "GPU: Unknown (workstation offline — not zero-filled)"
                : "GPU: Unknown (adapter telemetry not reported)";
        GpuAccessibilityName = gpuClamped is { } gAcc ? $"GPU {gAcc:0} percent{staleSuffix}" : "GPU unknown";

        var storageClamped = isOffline ? null : TelemetrySanitizer.ClampPercent(dto.FullestVolumeUsedPercent);
        StorageSortKey = storageClamped;
        var warnFlag = storageClamped >= storageCriticalPercent
            ? " !!"
            : storageClamped >= storageWarningPercent
                ? " !"
                : string.Empty;
        StorageDisplayText = storageClamped is { } stVal ? $"{stVal:0}%{warnFlag}" : "—";
        StorageBarValue = storageClamped ?? 0.0;
        StorageBarVisibility = storageClamped.HasValue ? Visibility.Visible : Visibility.Collapsed;
        StorageWarningGlyphVisibility = storageClamped >= storageWarningPercent ? Visibility.Visible : Visibility.Collapsed;
        var volId = string.IsNullOrWhiteSpace(dto.FullestVolumeId) ? "Monitored volume" : dto.FullestVolumeId;
        var volCapacity = dto.FullestVolumeFreeBytes is >= 0 && dto.FullestVolumeTotalBytes is > 0
            ? $" ({TelemetryPresentation.FormatBytes(dto.FullestVolumeFreeBytes.Value)} free of {TelemetryPresentation.FormatBytes(dto.FullestVolumeTotalBytes.Value)})"
            : string.Empty;
        StorageTooltip = storageClamped is { } st
            ? $"Fullest monitored volume capacity: {volId} at {st:0.0}%{volCapacity} ({volumeAge}; warn {storageWarningPercent:0}% / crit {storageCriticalPercent:0}%){staleSuffix}"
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
                "RDP requires Administrator, Supervisor, or RemoteAccess permission."),
            ConnectivityState.Online => (
                "RDP",
                "\uE8AF",
                true,
                $"Check policy and launch LAN RDP to {dto.DisplayName}"),
            ConnectivityState.Offline when !canRequestWake => (
                "Wake on LAN",
                "\uE7E8",
                false,
                "Wake on LAN requires Administrator, Supervisor, or RemoteAccess permission."),
            ConnectivityState.Offline => (
                "Wake on LAN",
                "\uE7E8",
                true,
                $"Send Wake on LAN magic packet for {dto.DisplayName} (offline ≠ powered off)"),
            _ => (
                "Recheck",
                "\uE72C",
                true,
                "Heartbeat is stale/unknown — recheck fleet connectivity before launching RDP or Wake")
        };

        RemoteActionAccessibilityName = $"{RemoteActionLabel} for {PrimaryIdentityText}";
        ColumnWidths = columnWidths ?? new WorkstationColumnWidths();
    }

    [ObservableProperty]
    public partial bool IsSelectedForBulk { get; set; }

    public DeviceSummaryDto Dto { get; }
    public Guid DeviceId => Dto.DeviceId;
    public string Hostname => Dto.Hostname;

    /// <summary>Alias when set, otherwise the computer name.</summary>
    public string DisplayName => Dto.DisplayName;
    public string SiteId => Dto.SiteId;
    public DateTimeOffset? LastSeenUtc => Dto.LastSeenUtc;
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
    public bool IsProtectionUnknown { get; }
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
    public Visibility StorageWarningGlyphVisibility { get; }
    public string StorageTooltip { get; }
    public string StorageAccessibilityName { get; }

    public string RemoteActionLabel { get; }
    public string RemoteActionGlyph { get; }
    public bool IsRemoteActionEnabled { get; }
    public string RemoteActionTooltip { get; }
    public string RemoteActionAccessibilityName { get; }

    public Visibility AssignedUserVisibility { get; }
    public Visibility CpuVisibility { get; }
    public Visibility RamVisibility { get; }
    public Visibility GpuVisibility { get; }
    public Visibility StorageVisibility { get; }
    public Visibility ProtectionVisibility { get; }
    public WorkstationColumnWidths ColumnWidths { get; }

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

public sealed partial class WorkstationsViewModel : ObservableObject, IAuthStateResettable
{
    private const string AllSitesOption = "All sites";
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private readonly AppSettings _settings;
    private readonly HashSet<Guid> _bulkCheckedIds = new();
    private List<DeviceSummaryDto> _allDevices = [];
    private WorkstationSortColumn _sortColumn = WorkstationSortColumn.Workstation;
    private bool _sortDescending;

    public WorkstationColumnWidths ColumnWidths { get; } = new();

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
    public partial bool IsShowingCachedSnapshot { get; set; }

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

    [ObservableProperty]
    public partial bool ShowAssignedUserColumn { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowCpuColumn { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowRamColumn { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowGpuColumn { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowStorageColumn { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowProtectionColumn { get; set; } = true;

    public bool ReduceMotion => AppThemeService.IsReducedMotionEffective(_settings);
    // Skeleton only until the first load completes; background refreshes (realtime hints) update rows in place.
    private bool _hasCompletedInitialLoad;
    private bool IsInitialLoad => IsLoading && !_hasCompletedInitialLoad;
    public Visibility LoadingVisibility => IsInitialLoad ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => !IsInitialLoad && FilteredWorkstations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CachedBannerVisibility => IsShowingCachedSnapshot ? Visibility.Visible : Visibility.Collapsed;

    public Visibility AssignedUserColumnVisibility => ShowAssignedUserColumn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CpuColumnVisibility => ShowCpuColumn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RamColumnVisibility => ShowRamColumn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GpuColumnVisibility => ShowGpuColumn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StorageColumnVisibility => ShowStorageColumn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProtectionColumnVisibility => ShowProtectionColumn ? Visibility.Visible : Visibility.Collapsed;

    public string WorkstationHeaderText => FormatHeader("Workstation", WorkstationSortColumn.Workstation);
    public string StatusHeaderText => FormatHeader("Status", WorkstationSortColumn.Status);
    public string LastSeenHeaderText => FormatHeader("Last seen", WorkstationSortColumn.LastSeen);
    public string AssignedUserHeaderText => FormatHeader("Assigned user", WorkstationSortColumn.AssignedUser);
    public string CpuHeaderText => FormatHeader("CPU", WorkstationSortColumn.Cpu);
    public string RamHeaderText => FormatHeader("RAM", WorkstationSortColumn.Ram);
    public string GpuHeaderText => FormatHeader("GPU", WorkstationSortColumn.Gpu);
    public string StorageHeaderText => FormatHeader("Storage", WorkstationSortColumn.Storage);
    public string ProtectionHeaderText => FormatHeader("Protection", WorkstationSortColumn.Protection);

    public int BulkSelectedCount => FilteredWorkstations.Count(w => w.IsSelectedForBulk);
    public bool CanBulkWake => BulkSelectedCount > 0;
    public string BulkWakeButtonText => BulkSelectedCount > 0
        ? $"Wake Selected ({BulkSelectedCount})"
        : "Wake Selected";

    public ObservableCollection<WorkstationItemViewModel> FilteredWorkstations { get; } = [];
    public ObservableCollection<string> SiteFilterOptions { get; } = [AllSitesOption];

    public int TotalCount => _allDevices.Count;
    public int OnlineCount => _allDevices.Count(d => ParseConnectivity(d) == ConnectivityState.Online);
    public int StaleCount => _allDevices.Count(d => ParseConnectivity(d) == ConnectivityState.Stale);
    public int OfflineCount => _allDevices.Count(d => ParseConnectivity(d) == ConnectivityState.Offline);
    public int ProtectedCount => _allDevices.Count(d => d.ProtectedModeActive);

    public string TotalCountText => TotalCount.ToString();
    public string OnlineCountText => OnlineCount.ToString();
    public string StaleCountText => StaleCount.ToString();
    public string OfflineCountText => OfflineCount.ToString();
    public string ProtectedCountText => ProtectedCount.ToString();

    public string FilteredCountSummaryText => FilteredWorkstations.Count == _allDevices.Count
        ? $"Showing {_allDevices.Count} enrolled workstation(s) (including offline)."
        : $"Showing {FilteredWorkstations.Count} of {_allDevices.Count} enrolled workstation(s).";

    public WorkstationsViewModel(HiveApiClient apiClient, MainViewModel mainViewModel, AppSettings settings)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
        _settings = settings;

        IsCompactDensity = settings.IsCompactDensity;
        if (Enum.TryParse<WorkstationSortColumn>(settings.UiPreferences.WorkstationsSortColumn, ignoreCase: true, out var savedCol))
        {
            _sortColumn = savedCol;
        }
        _sortDescending = settings.UiPreferences.WorkstationsSortDescending;

        var hidden = new HashSet<string>(settings.UiPreferences.WorkstationsHiddenColumns, StringComparer.OrdinalIgnoreCase);
        ShowAssignedUserColumn = !hidden.Contains("AssignedUser");
        ShowCpuColumn = !hidden.Contains("Cpu");
        ShowRamColumn = !hidden.Contains("Ram");
        ShowGpuColumn = !hidden.Contains("Gpu");
        ShowStorageColumn = !hidden.Contains("Storage");
        ShowProtectionColumn = !hidden.Contains("Protection");
    }

    public void ClearSensitiveState()
    {
        _allDevices = [];
        _bulkCheckedIds.Clear();
        FilteredWorkstations.Clear();
        SelectedWorkstation = null;
        IsShowingCachedSnapshot = false;
        StatusMessage = "Signed out";
        NotifyCountsChanged();
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(CachedBannerVisibility));
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilterAndSort();
    partial void OnSelectedSiteFilterChanged(string value) => ApplyFilterAndSort();
    partial void OnSelectedStatusFilterIndexChanged(int value) => ApplyFilterAndSort();
    partial void OnSelectedProtectionFilterIndexChanged(int value) => ApplyFilterAndSort();

    partial void OnIsCompactDensityChanged(bool value)
    {
        PersistColumnAndSortPreferences();
        ApplyFilterAndSort();
    }

    partial void OnShowAssignedUserColumnChanged(bool value) => OnColumnVisibilityUpdated();
    partial void OnShowCpuColumnChanged(bool value) => OnColumnVisibilityUpdated();
    partial void OnShowRamColumnChanged(bool value) => OnColumnVisibilityUpdated();
    partial void OnShowGpuColumnChanged(bool value) => OnColumnVisibilityUpdated();
    partial void OnShowStorageColumnChanged(bool value) => OnColumnVisibilityUpdated();
    partial void OnShowProtectionColumnChanged(bool value) => OnColumnVisibilityUpdated();

    private void OnColumnVisibilityUpdated()
    {
        OnPropertyChanged(nameof(AssignedUserColumnVisibility));
        OnPropertyChanged(nameof(CpuColumnVisibility));
        OnPropertyChanged(nameof(RamColumnVisibility));
        OnPropertyChanged(nameof(GpuColumnVisibility));
        OnPropertyChanged(nameof(StorageColumnVisibility));
        OnPropertyChanged(nameof(ProtectionColumnVisibility));
        PersistColumnAndSortPreferences();
        ApplyFilterAndSort();
    }

    public void SortBy(WorkstationSortColumn column)
    {
        if (_sortColumn == column)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortColumn = column;
            _sortDescending = column is WorkstationSortColumn.Cpu or WorkstationSortColumn.Ram or WorkstationSortColumn.Gpu or WorkstationSortColumn.Storage or WorkstationSortColumn.LastSeen;
        }

        PersistColumnAndSortPreferences();
        ApplyFilterAndSort();
    }

    public void NotifyBulkSelectionChanged()
    {
        _bulkCheckedIds.Clear();
        foreach (var item in FilteredWorkstations.Where(w => w.IsSelectedForBulk))
        {
            _bulkCheckedIds.Add(item.DeviceId);
        }

        OnPropertyChanged(nameof(BulkSelectedCount));
        OnPropertyChanged(nameof(CanBulkWake));
        OnPropertyChanged(nameof(BulkWakeButtonText));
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
        OnPropertyChanged(nameof(LoadingVisibility));
        StatusMessage = "Loading workstations...";

        try
        {
            var result = await _apiClient.GetWorkstationsAsync();

            if (!result.IsSuccess || result.Value is null)
            {
                if (result.ErrorKind is ApiErrorKind.Forbidden or ApiErrorKind.Unauthorized)
                {
                    _allDevices = [];
                    IsShowingCachedSnapshot = false;
                    RebuildSiteOptions();
                    ApplyFilterAndSort();
                    StatusMessage = result.ErrorMessage ?? "Access denied.";
                    _mainViewModel.ReportBanner(
                        result.ErrorKind == ApiErrorKind.Forbidden
                            ? ConnectivityBannerState.PermissionDenied
                            : ConnectivityBannerState.AuthError,
                        result.ErrorKind == ApiErrorKind.Forbidden ? "Workstations Access Denied" : "Authentication Required",
                        StatusMessage);
                }
                else if (_allDevices.Count > 0)
                {
                    // Offline resilience: retain last permitted read view while clearly marking it stale/offline.
                    IsShowingCachedSnapshot = true;
                    StatusMessage = $"Offline cached view ({LastRefreshedLocalText}) — live actions paused.";
                    ApplyFilterAndSort();
                }
                else
                {
                    _allDevices = [];
                    IsShowingCachedSnapshot = false;
                    RebuildSiteOptions();
                    ApplyFilterAndSort();
                    StatusMessage = result.ErrorMessage ?? "Unable to load workstations.";
                }

                return;
            }

            IsShowingCachedSnapshot = false;
            LastRefreshedLocalText = $"Updated {DateTimeOffset.Now:g}";
            _allDevices = [.. result.Value];
            _mainViewModel.UpdateSearchIndexWorkstations(_allDevices);
            RebuildSiteOptions();
            ApplyFilterAndSort();
            StatusMessage = $"Loaded {_allDevices.Count} enrolled workstation(s).";
        }
        finally
        {
            _hasCompletedInitialLoad = true;
            IsLoading = false;
            OnPropertyChanged(nameof(LoadingVisibility));
            OnPropertyChanged(nameof(EmptyVisibility));
            OnPropertyChanged(nameof(CachedBannerVisibility));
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

    public Task<ApiResult<BulkWakeResponse>> RequestBulkWakeAsync(
        string siteId,
        IReadOnlyList<Guid> deviceIds,
        string reason,
        CancellationToken cancellationToken = default) =>
        _apiClient.CreateBulkWakeAsync(
            new BulkWakeRequest(siteId, deviceIds, reason.Trim(), Confirmed: true),
            cancellationToken);

    private void RebuildSiteOptions()
    {
        var previous = string.IsNullOrWhiteSpace(SelectedSiteFilter) ? AllSitesOption : SelectedSiteFilter;
        var sites = _allDevices
            .Select(d => d.SiteId)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // In-place update: clearing the bound list resets the ComboBox selection on every refresh.
        SiteFilterOptions.ReconcileTo(sites.Prepend(AllSitesOption).ToList());

        if (_mainViewModel.ActiveSiteFilter is { } globalSite && SiteFilterOptions.Contains(globalSite) && previous == AllSitesOption)
        {
            SelectedSiteFilter = globalSite;
        }
        else
        {
            SelectedSiteFilter = SiteFilterOptions.Contains(previous) ? previous : AllSitesOption;
        }
    }

    private void ApplyFilterAndSort()
    {
        var actor = BuildCurrentActor();
        var query = SearchQuery?.Trim() ?? string.Empty;
        var siteFilter = string.IsNullOrWhiteSpace(SelectedSiteFilter) || SelectedSiteFilter == AllSitesOption
            ? null
            : SelectedSiteFilter;
        var warnPct = _settings.UiPreferences.StorageWarningPercent;
        var critPct = _settings.UiPreferences.StorageCriticalPercent;

        var items = new List<WorkstationItemViewModel>(_allDevices.Count);
        foreach (var d in _allDevices)
        {
            if (siteFilter is not null && !string.Equals(d.SiteId, siteFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var canRdp = actor is not null && ScopeAuthorizationService.CanRequestRdp(actor, d.SiteId);
            var canWake = actor is not null && ScopeAuthorizationService.CanRequestWake(actor, d.SiteId);
            var item = new WorkstationItemViewModel(
                d,
                IsCompactDensity,
                canRdp,
                canWake,
                warnPct,
                critPct,
                _bulkCheckedIds.Contains(d.DeviceId),
                AssignedUserColumnVisibility,
                CpuColumnVisibility,
                RamColumnVisibility,
                GpuColumnVisibility,
                StorageColumnVisibility,
                ProtectionColumnVisibility,
                ColumnWidths);
            item.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(WorkstationItemViewModel.IsSelectedForBulk))
                {
                    NotifyBulkSelectionChanged();
                }
            };

            if (SelectedStatusFilterIndex == 1 && item.Connectivity != ConnectivityState.Online) continue;
            if (SelectedStatusFilterIndex == 2 && item.Connectivity != ConnectivityState.Stale) continue;
            if (SelectedStatusFilterIndex == 3 && item.Connectivity != ConnectivityState.Offline) continue;


            if (!string.IsNullOrEmpty(query) &&
                !item.PrimaryIdentityText.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Hostname.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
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
            WorkstationSortColumn.LastSeen => _sortDescending
                ? items.OrderBy(i => i.LastSeenUtc is null ? 1 : 0).ThenByDescending(i => i.LastSeenUtc ?? DateTimeOffset.MinValue)
                : items.OrderBy(i => i.LastSeenUtc is null ? 1 : 0).ThenBy(i => i.LastSeenUtc ?? DateTimeOffset.MaxValue),
            WorkstationSortColumn.AssignedUser => _sortDescending
                ? items.OrderByDescending(i => i.AssignedUserDisplay, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(i => i.AssignedUserDisplay, StringComparer.OrdinalIgnoreCase),
            WorkstationSortColumn.Cpu => SortNullableMetric(items, i => i.CpuSortKey, _sortDescending),
            WorkstationSortColumn.Ram => SortNullableMetric(items, i => i.RamSortKey, _sortDescending),
            WorkstationSortColumn.Gpu => SortNullableMetric(items, i => i.GpuSortKey, _sortDescending),
            WorkstationSortColumn.Storage => SortNullableMetric(items, i => i.StorageSortKey, _sortDescending),
            WorkstationSortColumn.Protection => _sortDescending
                ? items.OrderByDescending(i => i.IsProtected).ThenBy(i => i.IsProtectionUnknown ? 1 : 0).ThenBy(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(i => i.IsProtected).ThenBy(i => i.IsProtectionUnknown ? 1 : 0).ThenBy(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase),
            _ => _sortDescending
                ? items.OrderByDescending(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(i => i.PrimaryIdentityText, StringComparer.OrdinalIgnoreCase)
        };

        var selectedId = SelectedWorkstation?.DeviceId;
        var sortedItems = sorted.ToList();

        // Reconcile by device id instead of Clear()+Add(): rows keep their position and containers, so a
        // background refresh no longer re-animates the whole table or resets the scroll position.
        FilteredWorkstations.ReconcileTo(sortedItems, vm => vm.DeviceId);
        var restoredSelection = selectedId is { } id
            ? sortedItems.FirstOrDefault(vm => vm.DeviceId == id)
            : null;

        SelectedWorkstation = restoredSelection;
        NotifyHeaderLabels();
        NotifyCountsChanged();
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(BulkSelectedCount));
        OnPropertyChanged(nameof(CanBulkWake));
        OnPropertyChanged(nameof(BulkWakeButtonText));
    }

    private void PersistColumnAndSortPreferences()
    {
        var hidden = new List<string>();
        if (!ShowAssignedUserColumn) hidden.Add("AssignedUser");
        if (!ShowCpuColumn) hidden.Add("Cpu");
        if (!ShowRamColumn) hidden.Add("Ram");
        if (!ShowGpuColumn) hidden.Add("Gpu");
        if (!ShowStorageColumn) hidden.Add("Storage");
        if (!ShowProtectionColumn) hidden.Add("Protection");

        _settings.UpdateUiPreferences(_settings.UiPreferences with
        {
            UiDensity = IsCompactDensity ? UiPreferencesSnapshot.DensityCompact : UiPreferencesSnapshot.DensityStandard,
            WorkstationsSortColumn = _sortColumn.ToString(),
            WorkstationsSortDescending = _sortDescending,
            WorkstationsHiddenColumns = hidden.ToArray()
        });
        _settings.Save();
    }

    private string FormatHeader(string label, WorkstationSortColumn column) =>
        _sortColumn == column
            ? $"{label} {(_sortDescending ? "▼" : "▲")}"
            : label;

    private void NotifyHeaderLabels()
    {
        OnPropertyChanged(nameof(WorkstationHeaderText));
        OnPropertyChanged(nameof(StatusHeaderText));
        OnPropertyChanged(nameof(LastSeenHeaderText));
        OnPropertyChanged(nameof(AssignedUserHeaderText));
        OnPropertyChanged(nameof(CpuHeaderText));
        OnPropertyChanged(nameof(RamHeaderText));
        OnPropertyChanged(nameof(GpuHeaderText));
        OnPropertyChanged(nameof(StorageHeaderText));
        OnPropertyChanged(nameof(ProtectionHeaderText));
    }

    private static IEnumerable<WorkstationItemViewModel> SortNullableMetric(
        IEnumerable<WorkstationItemViewModel> items,
        Func<WorkstationItemViewModel, double?> selector,
        bool descending)
    {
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
        OnPropertyChanged(nameof(TotalCountText));
        OnPropertyChanged(nameof(OnlineCountText));
        OnPropertyChanged(nameof(StaleCountText));
        OnPropertyChanged(nameof(OfflineCountText));
        OnPropertyChanged(nameof(ProtectedCountText));
        OnPropertyChanged(nameof(FilteredCountSummaryText));
    }

    private static ConnectivityState ParseConnectivity(DeviceSummaryDto dto) =>
        Enum.TryParse<ConnectivityState>(dto.ConnectivityState, ignoreCase: true, out var parsed)
            ? parsed
            : DeviceConnectivityEvaluator.Evaluate(dto.LastSeenUtc, DateTimeOffset.UtcNow);
}
