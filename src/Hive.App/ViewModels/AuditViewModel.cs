using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public sealed class AuditEventItemViewModel
{
    public AuditEventItemViewModel(AuditEventDto dto)
    {
        EventId = dto.EventId;
        OccurredAtUtc = dto.OccurredAtUtc.ToUniversalTime();
        OccurredAtUtcText = OccurredAtUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
        OccurredAtLocalText = dto.OccurredAtUtc.ToLocalTime().ToString("g");
        Action = dto.Action;
        ActorId = dto.ActorId;
        ObjectType = dto.ObjectType;
        ObjectId = dto.ObjectId;
        Result = dto.Result;
        SiteId = string.IsNullOrWhiteSpace(dto.SiteId) ? "-" : dto.SiteId;
        CorrelationId = dto.CorrelationId;
        SummaryJson = string.IsNullOrWhiteSpace(dto.SummaryJson) ? "{}" : dto.SummaryJson;
        AccessibilityName = $"{OccurredAtLocalText}: {Action} by {ActorId} on {ObjectType} {ObjectId}, result {Result}, site {SiteId}";
    }

    public Guid EventId { get; }
    public DateTimeOffset OccurredAtUtc { get; }
    public string OccurredAtUtcText { get; }
    public string OccurredAtLocalText { get; }
    public string Action { get; }
    public string ActorId { get; }
    public string ObjectType { get; }
    public string ObjectId { get; }
    public string Result { get; }
    public string SiteId { get; }
    public string CorrelationId { get; }
    public string SummaryJson { get; }
    public string AccessibilityName { get; }
}

public sealed class PeerCacheHostItemViewModel
{
    public PeerCacheHostItemViewModel(CacheHostDto dto)
    {
        DeviceId = dto.DeviceId;
        Hostname = dto.Hostname;
        SiteId = dto.SiteId;
        SecurityZone = dto.SecurityZone;
        EndpointUri = dto.EndpointUri;
        StatusDisplay = dto.IsQuarantined ? $"Quarantined ({dto.QuarantineReason ?? "integrity failure"})" : dto.Status;
        AccessibilityName = $"{Hostname}, site {SiteId}, zone {SecurityZone}, status {StatusDisplay}";
    }

    public Guid DeviceId { get; }
    public string Hostname { get; }
    public string SiteId { get; }
    public string SecurityZone { get; }
    public string EndpointUri { get; }
    public string StatusDisplay { get; }
    public string AccessibilityName { get; }
}

public sealed partial class AuditViewModel : ObservableObject, IAuthStateResettable
{
    private const int DefaultPageSize = 50;

    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private readonly LocalAgentIpcClient? _localIpcClient;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyPropertyChangedFor(nameof(LoadingVisibility))]
    [NotifyCanExecuteChangedFor(nameof(ToggleEmergencyStopCommand))]
    [NotifyCanExecuteChangedFor(nameof(TogglePeerCacheKillSwitchCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyFiltersCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearEventFiltersCommand))]
    [NotifyCanExecuteChangedFor(nameof(FilterBySelectedCorrelationCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextPageCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string RoleScopeSummaryText { get; set; } = "Checking permissions...";

    [ObservableProperty]
    public partial string LastRefreshedLocalText { get; set; } = "Never";

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity FeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string FeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FeedbackMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanViewOperationalHealth { get; set; }

    [ObservableProperty]
    public partial Visibility OperationalHealthVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleEmergencyStopCommand))]
    public partial bool CanOperateEmergencyStop { get; set; }

    [ObservableProperty]
    public partial Visibility EmergencyStopControlsVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyFiltersCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearEventFiltersCommand))]
    [NotifyCanExecuteChangedFor(nameof(FilterBySelectedCorrelationCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextPageCommand))]
    public partial bool CanViewAudit { get; set; }

    [ObservableProperty]
    public partial Visibility AuditLogVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility AuditRestrictedNoticeVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial string OperationalStatusValue { get; set; } = "-";

    [ObservableProperty]
    public partial string StorageProviderValue { get; set; } = "-";

    [ObservableProperty]
    public partial string ProtocolVersionValue { get; set; } = "-";

    [ObservableProperty]
    public partial string ActiveDeploymentLeaseCountValue { get; set; } = "-";

    [ObservableProperty]
    public partial string PendingOutboxCountValue { get; set; } = "-";

    [ObservableProperty]
    public partial string LastTelemetryPruneUtcValue { get; set; } = "Never";

    [ObservableProperty]
    public partial string LastTelemetryPruneLocalValue { get; set; } = "Never";

    [ObservableProperty]
    public partial bool DeploymentsPaused { get; set; }

    [ObservableProperty]
    public partial string PauseReason { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EmergencyStopButtonText { get; set; } = "Pause Deployments (Emergency Stop)";

    [ObservableProperty]
    public partial string EmergencyStopReason { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool InvalidateActiveLeases { get; set; }

    [ObservableProperty]
    public partial string SiteIdFilter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ActionFilter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ActorIdFilter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ResultFilter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TargetFilter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CorrelationFilter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool UseDateRangeFilter { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? FromDateOffset { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? ToDateOffset { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedEventVisibility))]
    [NotifyCanExecuteChangedFor(nameof(FilterBySelectedCorrelationCommand))]
    public partial AuditEventItemViewModel? SelectedAuditEvent { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PreviousPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextPageCommand))]
    public partial int CurrentPage { get; set; } = 1;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PreviousPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextPageCommand))]
    public partial int TotalCount { get; set; }

    [ObservableProperty]
    public partial string PageSummaryText { get; set; } = "Page 1 · 0 total event(s)";

    [ObservableProperty]
    public partial Visibility EmptyAuditEventsVisibility { get; set; } = Visibility.Visible;

    // E11 — Offline Resilience & Capacity
    [ObservableProperty]
    public partial string FleetDevicesSummaryValue { get; set; } = "-";

    [ObservableProperty]
    public partial string DegradedQueuesValue { get; set; } = "-";

    [ObservableProperty]
    public partial string PendingQueueItemsValue { get; set; } = "-";

    [ObservableProperty]
    public partial string DeduplicatedEventsValue { get; set; } = "-";

    [ObservableProperty]
    public partial string EstimatedDailySamplesValue { get; set; } = "-";

    [ObservableProperty]
    public partial string LocalAgentSyncSummaryValue { get; set; } = "Local IPC unavailable";

    // E12 — Optional Peer Package Cache
    [ObservableProperty]
    public partial string PeerCacheModeValue { get; set; } = "Disabled (Default)";

    [ObservableProperty]
    public partial string PeerCacheHostsSummaryValue { get; set; } = "0 approved / 0 active / 0 quarantined";

    [ObservableProperty]
    public partial string PeerCacheTransferSummaryValue { get; set; } = "0 B peer / 0 fallbacks / 0 corrupt";

    [ObservableProperty]
    public partial bool PeerCacheKillSwitchActive { get; set; }

    [ObservableProperty]
    public partial string PeerCacheKillSwitchReason { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PeerCacheKillSwitchButtonText { get; set; } = "Activate Peer Cache Kill Switch";

    [ObservableProperty]
    public partial Visibility EmptyPeerCacheHostsVisibility { get; set; } = Visibility.Visible;

    // E13 — Optional Server High Availability
    [ObservableProperty]
    public partial string HaModeValue { get; set; } = "Disabled (Single Primary Default)";

    [ObservableProperty]
    public partial string HaPrimaryEpochValue { get; set; } = "-";

    [ObservableProperty]
    public partial string HaReplicationBackupValue { get; set; } = "-";

    [ObservableProperty]
    public partial string HaConsistencyValue { get; set; } = "-";

    [ObservableProperty]
    public partial string HaWorkerLeasesValue { get; set; } = "-";

    [ObservableProperty]
    public partial string HaAlertsSummaryValue { get; set; } = "None";

    public bool IsNotBusy => !IsBusy;

    // Skeleton only until the first load completes; later refreshes keep the current content on screen
    // instead of inserting the skeleton above it (which shifted the layout and read as flashing).
    private bool _hasCompletedInitialLoad;
    private bool IsInitialLoad => IsBusy && !_hasCompletedInitialLoad;
    public Visibility LoadingVisibility => IsInitialLoad ? Visibility.Visible : Visibility.Collapsed;

    partial void OnIsBusyChanged(bool value)
    {
        if (!value)
        {
            _hasCompletedInitialLoad = true;
        }
    }

    public bool ReduceMotion => AppThemeService.IsReducedMotionEffective(App.Settings);

    public Visibility HasSelectedEventVisibility => SelectedAuditEvent is not null ? Visibility.Visible : Visibility.Collapsed;

    public void ClearSensitiveState() => ApplyUnauthenticatedState();

    public ObservableCollection<AuditEventItemViewModel> AuditEvents { get; } = [];

    public ObservableCollection<PeerCacheHostItemViewModel> PeerCacheHosts { get; } = [];

    public AuditViewModel(
        HiveApiClient apiClient,
        MainViewModel mainViewModel,
        LocalAgentIpcClient? localIpcClient = null)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
        _localIpcClient = localIpcClient;
    }

    [RelayCommand]
    public Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            var me = await ResolveCurrentUserAsync();
            if (me is null)
            {
                ApplyUnauthenticatedState();
                return;
            }

            var actor = ToActorIdentity(me);
            UpdateCapabilities(actor);

            var errors = new List<string>();

            if (CanViewOperationalHealth)
            {
                await LoadOperationalStatusCoreAsync(errors);
                await LoadResilienceAndPeerCacheCoreAsync(errors);
            }
            else
            {
                ResetOperationalStatusFields();
            }

            await LoadLocalAgentResilienceCoreAsync();

            if (CanViewAudit)
            {
                await LoadAuditEventsCoreAsync(errors);
            }
            else
            {
                AuditEvents.Clear();
                TotalCount = 0;
                EmptyAuditEventsVisibility = Visibility.Visible;
                UpdatePageSummary();
            }

            LastRefreshedLocalText = $"Updated {DateTimeOffset.Now:g}";
            if (errors.Count > 0)
            {
                SetFeedback(InfoBarSeverity.Warning, "Partial Load Warning", string.Join(" | ", errors));
            }
            else if (IsFeedbackOpen && FeedbackSeverity == InfoBarSeverity.Warning)
            {
                IsFeedbackOpen = false;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanApplyFilters))]
    private async Task ApplyFiltersAsync()
    {
        CurrentPage = 1;
        await ReloadAuditPageAsync();
    }

    [RelayCommand(CanExecute = nameof(CanApplyFilters))]
    private async Task ClearEventFiltersAsync()
    {
        SiteIdFilter = string.Empty;
        ActionFilter = string.Empty;
        ActorIdFilter = string.Empty;
        ResultFilter = string.Empty;
        TargetFilter = string.Empty;
        CorrelationFilter = string.Empty;
        UseDateRangeFilter = false;
        FromDateOffset = null;
        ToDateOffset = null;
        SelectedAuditEvent = null;
        CurrentPage = 1;
        await ReloadAuditPageAsync();
    }

    private bool CanFilterBySelectedCorrelation() =>
        CanApplyFilters() &&
        SelectedAuditEvent is not null &&
        !string.IsNullOrWhiteSpace(SelectedAuditEvent.CorrelationId);

    [RelayCommand(CanExecute = nameof(CanFilterBySelectedCorrelation))]
    private async Task FilterBySelectedCorrelationAsync()
    {
        if (SelectedAuditEvent is null || string.IsNullOrWhiteSpace(SelectedAuditEvent.CorrelationId))
        {
            return;
        }

        CorrelationFilter = SelectedAuditEvent.CorrelationId;
        CurrentPage = 1;
        await ReloadAuditPageAsync();
    }

    [RelayCommand(CanExecute = nameof(CanGoToPreviousPage))]
    private async Task PreviousPageAsync()
    {
        if (CurrentPage <= 1)
        {
            return;
        }

        CurrentPage--;
        await ReloadAuditPageAsync();
    }

    [RelayCommand(CanExecute = nameof(CanGoToNextPage))]
    private async Task NextPageAsync()
    {
        if (!HasNextPage())
        {
            return;
        }

        CurrentPage++;
        await ReloadAuditPageAsync();
    }

    [RelayCommand(CanExecute = nameof(CanApplyFilters))]
    private async Task ExportCsvAsync()
    {
        if (!CanViewAudit)
        {
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", "Only Auditor or Administrator roles can export audit logs.");
            return;
        }

        IsBusy = true;
        try
        {
            var exportResult = await _apiClient.ExportAuditAsync(
                "csv",
                SiteIdFilter,
                ActionFilter,
                ActorIdFilter,
                ResultFilter);

            if (!exportResult.IsSuccess || exportResult.Value is null)
            {
                SetFeedback(
                    InfoBarSeverity.Error,
                    "Audit Export Failed",
                    exportResult.ErrorMessage ?? "Unable to export scoped audit log.");
                return;
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var exportsDir = Path.Combine(localAppData, "CordonHive", "Exports");
            Directory.CreateDirectory(exportsDir);

            var fileName = $"audit-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.csv";
            var fullPath = Path.Combine(exportsDir, fileName);
            await File.WriteAllTextAsync(fullPath, exportResult.Value, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var savedMessage = $"Exported scoped audit CSV to {fullPath}";
            SetFeedback(InfoBarSeverity.Success, "Audit CSV Exported", savedMessage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetFeedback(InfoBarSeverity.Error, "File Write Failed", $"Could not write audit CSV file: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteEmergencyStop))]
    private async Task ToggleEmergencyStopAsync()
    {
        if (!CanOperateEmergencyStop)
        {
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", "Only Administrator accounts can operate the deployment emergency stop.");
            return;
        }

        if (string.IsNullOrWhiteSpace(EmergencyStopReason))
        {
            SetFeedback(InfoBarSeverity.Warning, "Reason Required", "Enter a mandatory operational reason before changing emergency stop state.");
            return;
        }

        IsBusy = true;
        try
        {
            var targetPause = !DeploymentsPaused;
            var request = new EmergencyStopRequest(
                PauseDeployments: targetPause,
                InvalidateActiveLeases: targetPause && InvalidateActiveLeases,
                Reason: EmergencyStopReason.Trim());

            var result = await _apiClient.SetEmergencyStopAsync(request);
            if (!result.IsSuccess || result.Value is null)
            {
                SetFeedback(
                    InfoBarSeverity.Error,
                    "Emergency Stop Failed",
                    result.ErrorMessage ?? "Unable to update deployment emergency stop state.");
                return;
            }

            EmergencyStopReason = string.Empty;
            InvalidateActiveLeases = false;

            var errors = new List<string>();
            await LoadOperationalStatusCoreAsync(errors);
            if (CanViewAudit)
            {
                await LoadAuditEventsCoreAsync(errors);
            }

            var actionSummary = result.Value.DeploymentsPaused
                ? $"Deployments paused ({result.Value.InvalidatedLeaseCount} lease(s) invalidated). Reason: {result.Value.Reason}"
                : $"Deployments resumed. Reason: {result.Value.Reason}";
            SetFeedback(
                result.Value.DeploymentsPaused ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                result.Value.DeploymentsPaused ? "Emergency Stop Activated" : "Deployments Resumed",
                actionSummary);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanExecuteEmergencyStop() => !IsBusy && CanOperateEmergencyStop;

    private bool CanApplyFilters() => !IsBusy && CanViewAudit;

    private bool CanGoToPreviousPage() => !IsBusy && CanViewAudit && CurrentPage > 1;

    private bool CanGoToNextPage() => !IsBusy && CanViewAudit && HasNextPage();

    private bool HasNextPage() => CurrentPage * DefaultPageSize < TotalCount;

    private async Task ReloadAuditPageAsync()
    {
        if (!CanViewAudit)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var errors = new List<string>();
            await LoadAuditEventsCoreAsync(errors);
            LastRefreshedLocalText = $"Updated {DateTimeOffset.Now:g}";
            if (errors.Count > 0)
            {
                SetFeedback(InfoBarSeverity.Warning, "Audit Query Warning", string.Join(" | ", errors));
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadOperationalStatusCoreAsync(List<string> errors)
    {
        var statusResult = await _apiClient.GetOperationalStatusAsync();
        if (!statusResult.IsSuccess || statusResult.Value is null)
        {
            errors.Add($"Operations Status: {statusResult.ErrorMessage ?? "Unavailable"}");
            return;
        }

        var status = statusResult.Value;
        OperationalStatusValue = status.Status;
        StorageProviderValue = status.StorageProvider;
        ProtocolVersionValue = status.ProtocolVersion;
        ActiveDeploymentLeaseCountValue = status.ActiveDeploymentLeaseCount.ToString();
        PendingOutboxCountValue = status.PendingOutboxCount.ToString();
        LastTelemetryPruneUtcValue = status.LastTelemetryPruneUtc is { } pruned
            ? pruned.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'")
            : "Never";
        LastTelemetryPruneLocalValue = status.LastTelemetryPruneUtc is { } prunedLocal
            ? prunedLocal.ToLocalTime().ToString("g")
            : "Never";

        DeploymentsPaused = status.DeploymentsPaused;
        PauseReason = string.IsNullOrWhiteSpace(status.PauseReason)
            ? "Deployments are paused by administrator emergency stop."
            : status.PauseReason;
        EmergencyStopButtonText = status.DeploymentsPaused
            ? "Resume Deployments"
            : "Pause Deployments (Emergency Stop)";
    }

    [RelayCommand(CanExecute = nameof(CanExecuteEmergencyStop))]
    private async Task TogglePeerCacheKillSwitchAsync()
    {
        if (!CanOperateEmergencyStop)
        {
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", "Only Administrator accounts can operate the peer cache kill switch.");
            return;
        }

        if (string.IsNullOrWhiteSpace(PeerCacheKillSwitchReason))
        {
            SetFeedback(InfoBarSeverity.Warning, "Reason Required", "Enter a mandatory operational reason before toggling the peer cache kill switch.");
            return;
        }

        IsBusy = true;
        try
        {
            var enable = !PeerCacheKillSwitchActive;
            var result = await _apiClient.UpdatePeerCacheKillSwitchAsync(
                new PeerCacheKillSwitchRequest(enable, RevokeActiveGrants: enable, PeerCacheKillSwitchReason.Trim()));
            if (!result.IsSuccess || result.Value is null)
            {
                SetFeedback(InfoBarSeverity.Error, "Peer Cache Kill Switch Failed", result.ErrorMessage ?? "Unable to update kill switch.");
                return;
            }

            PeerCacheKillSwitchReason = string.Empty;
            var errors = new List<string>();
            await LoadResilienceAndPeerCacheCoreAsync(errors);
            SetFeedback(
                result.Value.KillSwitchActive ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                result.Value.KillSwitchActive ? "Peer Cache Kill Switch Activated" : "Peer Cache Kill Switch Cleared",
                result.Value.KillSwitchActive
                    ? $"Peer cache halted ({result.Value.RevokedGrantCount} grant(s) revoked). Reason: {result.Value.Reason}"
                    : $"Peer cache kill switch cleared. Reason: {result.Value.Reason}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadResilienceAndPeerCacheCoreAsync(List<string> errors)
    {
        var capResult = await _apiClient.GetCapacitySnapshotAsync();
        if (capResult.IsSuccess && capResult.Value is { } cap)
        {
            FleetDevicesSummaryValue = $"{cap.OnlineDevices} online / {cap.StaleOrOfflineDevices} stale ({cap.TotalDevices} total)";
            DegradedQueuesValue = cap.DevicesWithDegradedQueues.ToString();
            PendingQueueItemsValue = $"{cap.TotalReportedPendingQueueItems} pending / {cap.TotalReportedDroppedRoutineItems} dropped";
            DeduplicatedEventsValue = cap.DeduplicatedEventsTotal.ToString();
            EstimatedDailySamplesValue = $"{cap.EstimatedDailySamplesAt10s:N0} / day @ 10s";
        }
        else
        {
            errors.Add($"Capacity Snapshot: {capResult.ErrorMessage ?? "Unavailable"}");
        }

        var peerStatusResult = await _apiClient.GetPeerCacheStatusAsync();
        if (peerStatusResult.IsSuccess && peerStatusResult.Value is { } peer)
        {
            PeerCacheKillSwitchActive = peer.KillSwitchActive;
            PeerCacheModeValue = peer.KillSwitchActive
                ? $"Kill Switch Active ({peer.KillSwitchReason ?? "halted"})"
                : peer.Enabled ? "Enabled (Opt-In LAN)" : "Disabled (Default)";
            PeerCacheHostsSummaryValue = $"{peer.ApprovedHostCount} approved / {peer.ActiveHostCount} active / {peer.QuarantinedHostCount} quarantined";
            PeerCacheTransferSummaryValue = $"{peer.PeerBytesServedTotal:N0} B peer / {peer.CentralFallbackCountTotal} fallbacks / {peer.CorruptPeerEventsTotal} corrupt";
            PeerCacheKillSwitchButtonText = peer.KillSwitchActive
                ? "Clear Peer Cache Kill Switch"
                : "Activate Peer Cache Kill Switch";
        }

        var hostsResult = await _apiClient.GetPeerCacheHostsAsync();
        PeerCacheHosts.Clear();
        if (hostsResult.IsSuccess && hostsResult.Value is not null)
        {
            foreach (var h in hostsResult.Value)
            {
                PeerCacheHosts.Add(new PeerCacheHostItemViewModel(h));
            }
        }

        EmptyPeerCacheHostsVisibility = PeerCacheHosts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var haResult = await _apiClient.GetHighAvailabilityStatusAsync();
        if (haResult.IsSuccess && haResult.Value is { } ha)
        {
            HaModeValue = ha.Enabled
                ? $"Enabled ({ha.ClusterRole} · {ha.ClusterState})"
                : $"Disabled (Single Primary Default · {ha.ClusterRole})";
            HaPrimaryEpochValue = $"{ha.PrimaryNodeId} · Epoch #{ha.FencingEpoch}";
            var lagDisplay = ha.StandbyLagSeconds.HasValue ? $"{ha.StandbyLagSeconds.Value:F1}s lag" : "No standby";
            var backupDisplay = ha.BackupWithinRpo ? "Backup within RPO" : "Backup stale/unreported";
            HaReplicationBackupValue = $"{ha.ReplicationMode} ({lagDisplay}) · {backupDisplay}";
            HaConsistencyValue = $"Artifacts: {(ha.ArtifactManifestConsistent ? "OK" : "Mismatch")} · Escrow v{ha.ActiveEscrowKeyVersion}: {(ha.EscrowKeyConsistent ? "OK" : "Mismatch")}";
            HaWorkerLeasesValue = ha.ActiveWorkerLeases.Count == 0
                ? "None active"
                : string.Join(", ", ha.ActiveWorkerLeases.Select(l => $"{l.LeaseName}={l.HolderInstanceId}"));
            HaAlertsSummaryValue = ha.ActiveAlerts.Count == 0
                ? "None"
                : string.Join(", ", ha.ActiveAlerts);
        }
    }

    private async Task LoadLocalAgentResilienceCoreAsync()
    {
        if (_localIpcClient is null)
        {
            LocalAgentSyncSummaryValue = "Local IPC not configured";
            return;
        }

        var ipcResult = await _localIpcClient.GetResilienceStatusAsync();
        if (!ipcResult.IsAvailable || ipcResult.Value is null)
        {
            LocalAgentSyncSummaryValue = ipcResult.StatusMessage;
            return;
        }

        var r = ipcResult.Value;
        var syncText = r.LastSuccessfulSyncUtc is { } lastSync
            ? lastSync.ToLocalTime().ToString("g")
            : "Never synced";
        var privText = r.PrivilegedWorkBlocked ? "Blocked (Fail-Closed)" : "Eligible";
        LocalAgentSyncSummaryValue = $"{r.ConnectivityState} · Last sync: {syncText} · Backlog: {r.QueueHealth.TotalPendingCount} (drops {r.QueueHealth.DroppedRoutineCount}) · Privileged: {privText}";
    }

    private async Task LoadAuditEventsCoreAsync(List<string> errors)
    {
        var auditResult = await _apiClient.GetAuditEventsAsync(
            CurrentPage,
            DefaultPageSize,
            SiteIdFilter,
            ActionFilter,
            ActorIdFilter,
            ResultFilter);

        if (!auditResult.IsSuccess || auditResult.Value is null)
        {
            errors.Add($"Audit Log: {auditResult.ErrorMessage ?? "Unavailable"}");
            return;
        }

        var page = auditResult.Value;
        var targetQuery = TargetFilter.Trim();
        var correlationQuery = CorrelationFilter.Trim();
        DateTimeOffset? fromBoundUtc = UseDateRangeFilter && FromDateOffset is { } fromVal
            ? new DateTimeOffset(fromVal.LocalDateTime.Date, TimeZoneInfo.Local.GetUtcOffset(fromVal.LocalDateTime.Date)).ToUniversalTime()
            : null;
        DateTimeOffset? toBoundUtc = UseDateRangeFilter && ToDateOffset is { } toVal
            ? new DateTimeOffset(toVal.LocalDateTime.Date.AddDays(1).AddTicks(-1), TimeZoneInfo.Local.GetUtcOffset(toVal.LocalDateTime.Date)).ToUniversalTime()
            : null;

        var previousSelectedId = SelectedAuditEvent?.EventId;
        AuditEvents.Clear();
        AuditEventItemViewModel? restoredSelection = null;

        foreach (var item in page.Items)
        {
            if (!string.IsNullOrWhiteSpace(targetQuery) &&
                !item.ObjectId.Contains(targetQuery, StringComparison.OrdinalIgnoreCase) &&
                !item.ObjectType.Contains(targetQuery, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(correlationQuery) &&
                !item.CorrelationId.Contains(correlationQuery, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var utc = item.OccurredAtUtc.ToUniversalTime();
            if (fromBoundUtc is { } from && utc < from)
            {
                continue;
            }

            if (toBoundUtc is { } to && utc > to)
            {
                continue;
            }

            var vm = new AuditEventItemViewModel(item);
            AuditEvents.Add(vm);
            if (previousSelectedId == vm.EventId)
            {
                restoredSelection = vm;
            }
        }

        SelectedAuditEvent = restoredSelection;
        CurrentPage = Math.Max(1, page.Page);
        TotalCount = Math.Max(0, page.TotalCount);
        EmptyAuditEventsVisibility = AuditEvents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePageSummary();
    }

    private void UpdatePageSummary()
    {
        var totalPages = Math.Max(1, (int)Math.Ceiling(TotalCount / (double)DefaultPageSize));
        PageSummaryText = $"Page {CurrentPage} of {totalPages} · {TotalCount} total event(s)";
        PreviousPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
    }

    private async Task<MeResponse?> ResolveCurrentUserAsync()
    {
        if (_mainViewModel.CurrentUser is { } cached)
        {
            return cached;
        }

        var meResult = await _apiClient.GetMeAsync();
        if (meResult.IsSuccess && meResult.Value is not null)
        {
            return meResult.Value;
        }

        var severity = meResult.ErrorKind is ApiErrorKind.Unauthorized or ApiErrorKind.Forbidden
            ? InfoBarSeverity.Error
            : InfoBarSeverity.Warning;
        SetFeedback(
            severity,
            "Authentication Required",
            meResult.ErrorMessage ?? "Sign in to load audit and operational telemetry.");
        return null;
    }

    private void UpdateCapabilities(ActorIdentity actor)
    {
        CanViewOperationalHealth = ScopeAuthorizationService.CanViewOperationalHealth(actor);
        CanOperateEmergencyStop = ScopeAuthorizationService.CanOperateEmergencyStop(actor);
        CanViewAudit = ScopeAuthorizationService.CanViewAudit(actor);

        OperationalHealthVisibility = CanViewOperationalHealth ? Visibility.Visible : Visibility.Collapsed;
        EmergencyStopControlsVisibility = CanOperateEmergencyStop ? Visibility.Visible : Visibility.Collapsed;
        AuditLogVisibility = CanViewAudit ? Visibility.Visible : Visibility.Collapsed;
        AuditRestrictedNoticeVisibility = CanViewAudit ? Visibility.Collapsed : Visibility.Visible;

        var rolesDisplay = actor.Roles.Count > 0
            ? string.Join(", ", actor.Roles.Select(r => r.ToString()))
            : "None";

        RoleScopeSummaryText = (CanViewAudit, CanOperateEmergencyStop) switch
        {
            (true, true) => $"Full Audit & Emergency Stop Control · Roles: {rolesDisplay}",
            (true, false) => $"Scoped Audit & Operations Read-Only · Roles: {rolesDisplay}",
            (false, _) when CanViewOperationalHealth => $"Operational Health Read-Only (Audit log requires Auditor or Administrator) · Roles: {rolesDisplay}",
            _ => $"Access Restricted · Roles: {rolesDisplay}"
        };
    }

    private void ApplyUnauthenticatedState()
    {
        CanViewOperationalHealth = false;
        CanOperateEmergencyStop = false;
        CanViewAudit = false;
        OperationalHealthVisibility = Visibility.Collapsed;
        EmergencyStopControlsVisibility = Visibility.Collapsed;
        AuditLogVisibility = Visibility.Collapsed;
        AuditRestrictedNoticeVisibility = Visibility.Visible;
        RoleScopeSummaryText = "Not signed in";
        ResetOperationalStatusFields();
        AuditEvents.Clear();
        SelectedAuditEvent = null;
        TotalCount = 0;
        CurrentPage = 1;
        EmptyAuditEventsVisibility = Visibility.Visible;
        UpdatePageSummary();
    }

    private void ResetOperationalStatusFields()
    {
        OperationalStatusValue = "-";
        StorageProviderValue = "-";
        ProtocolVersionValue = "-";
        ActiveDeploymentLeaseCountValue = "-";
        PendingOutboxCountValue = "-";
        LastTelemetryPruneUtcValue = "Never";
        LastTelemetryPruneLocalValue = "Never";
        DeploymentsPaused = false;
        PauseReason = string.Empty;
        EmergencyStopButtonText = "Pause Deployments (Emergency Stop)";
        FleetDevicesSummaryValue = "-";
        DegradedQueuesValue = "-";
        PendingQueueItemsValue = "-";
        DeduplicatedEventsValue = "-";
        EstimatedDailySamplesValue = "-";
        PeerCacheModeValue = "Disabled (Default)";
        PeerCacheHostsSummaryValue = "0 approved / 0 active / 0 quarantined";
        PeerCacheTransferSummaryValue = "0 B peer / 0 fallbacks / 0 corrupt";
        PeerCacheKillSwitchActive = false;
        PeerCacheKillSwitchReason = string.Empty;
        PeerCacheKillSwitchButtonText = "Activate Peer Cache Kill Switch";
        PeerCacheHosts.Clear();
        EmptyPeerCacheHostsVisibility = Visibility.Visible;
        HaModeValue = "Disabled (Single Primary Default)";
        HaPrimaryEpochValue = "-";
        HaReplicationBackupValue = "-";
        HaConsistencyValue = "-";
        HaWorkerLeasesValue = "-";
        HaAlertsSummaryValue = "None";
    }

    private void SetFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackSeverity = severity;
        FeedbackTitle = title;
        FeedbackMessage = message;
        StatusMessage = message;
        IsFeedbackOpen = true;
    }

    private static ActorIdentity ToActorIdentity(MeResponse me)
    {
        var roles = new HashSet<HiveRole>();
        foreach (var raw in me.Roles)
        {
            if (Enum.TryParse<HiveRole>(raw, ignoreCase: true, out var parsed))
            {
                roles.Add(parsed);
            }
        }

        var sites = new HashSet<string>(me.AllowedSiteIds, StringComparer.OrdinalIgnoreCase);
        return new ActorIdentity(
            me.UserSid,
            me.DisplayName,
            roles,
            sites,
            me.AllSitesAccess,
            IsDevice: false,
            DeviceId: null);
    }
}
