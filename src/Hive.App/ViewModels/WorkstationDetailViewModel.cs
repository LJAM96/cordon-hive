using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Devices;
using Hive.Domain.Fleet;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public sealed class SessionItemViewModel
{
    public SessionItemViewModel(ObservedSessionDto dto)
    {
        SessionId = dto.SessionId;
        UserSidDisplay = string.IsNullOrWhiteSpace(dto.UserSid) ? "System / Unauthenticated" : dto.UserSid;
        SessionState = string.IsNullOrWhiteSpace(dto.SessionState) ? "Unknown" : dto.SessionState;
        ObservedLocalText = dto.ObservedAtUtc.ToLocalTime().ToString("g");
    }

    public int SessionId { get; }
    public string UserSidDisplay { get; }
    public string SessionState { get; }
    public string ObservedLocalText { get; }
    public string HeaderText => $"Session {SessionId} ({SessionState})";
}

public sealed class TelemetryTrendBucketItemViewModel
{
    public TelemetryTrendBucketItemViewModel(TelemetryTrendBucketDto dto)
    {
        BucketWindowText = dto.BucketStartUtc.ToLocalTime().ToString("g");
        CpuSummaryText = FormatAvgMax("CPU", dto.AvgCpuPercent, dto.MaxCpuPercent);
        MemorySummaryText = FormatAvgMax("RAM", dto.AvgMemoryUsedPercent, dto.MaxMemoryUsedPercent);
        DiskSummaryText = dto.AvgDiskActivePercent is { } disk
            ? $"Disk: {disk:0.0}% avg"
            : "Disk: Unknown";
        SampleCountText = $"{dto.SampleCount} sample(s)";
        AccessibilityName = $"{BucketWindowText}: {CpuSummaryText}, {MemorySummaryText}, {DiskSummaryText}, {SampleCountText}";
    }

    public string BucketWindowText { get; }
    public string CpuSummaryText { get; }
    public string MemorySummaryText { get; }
    public string DiskSummaryText { get; }
    public string SampleCountText { get; }
    public string AccessibilityName { get; }

    private static string FormatAvgMax(string label, double? avg, double? max)
    {
        if (avg is null)
        {
            return $"{label}: Unknown";
        }

        return max is { } maxVal
            ? $"{label}: {avg.Value:0.0}% avg / {maxVal:0.0}% max"
            : $"{label}: {avg.Value:0.0}% avg";
    }
}

public sealed class HardwareChangeItemViewModel
{
    public HardwareChangeItemViewModel(HardwareChangeDto dto)
    {
        ComponentSummaryText = $"{dto.ComponentCategory} / {dto.ComponentKey}";
        ChangeType = string.IsNullOrWhiteSpace(dto.ChangeType) ? "Updated" : dto.ChangeType;
        ConfidenceText = string.IsNullOrWhiteSpace(dto.Confidence) ? "Confidence: Unknown" : $"Confidence: {dto.Confidence}";
        DetectedLocalText = dto.DetectedAtUtc.ToLocalTime().ToString("g");
        AccessibilityName = $"{DetectedLocalText}: {ComponentSummaryText} {ChangeType} ({ConfidenceText})";
    }

    public string ComponentSummaryText { get; }
    public string ChangeType { get; }
    public string ConfidenceText { get; }
    public string DetectedLocalText { get; }
    public string AccessibilityName { get; }
}

public sealed class HealthEventItemViewModel
{
    public HealthEventItemViewModel(SanitizedHealthEventDto dto)
    {
        var count = Math.Max(1, dto.OccurrenceCount);
        HeaderText = $"{dto.Provider} #{dto.EventId} ({dto.Level})";
        ChannelCategoryText = $"{dto.Channel} · {dto.Category} · x{count}";
        SanitisedReason = string.IsNullOrWhiteSpace(dto.SanitisedReason) ? "Event recorded." : dto.SanitisedReason;
        OccurredLocalText = dto.OccurredAtUtc.ToLocalTime().ToString("g");
        AccessibilityName = $"{OccurredLocalText}: {HeaderText}, {ChannelCategoryText}, {SanitisedReason}";
    }

    public string HeaderText { get; }
    public string ChannelCategoryText { get; }
    public string SanitisedReason { get; }
    public string OccurredLocalText { get; }
    public string AccessibilityName { get; }
}

public sealed class WakeRequestItemViewModel
{
    public WakeRequestItemViewModel(WakeRequestDto dto, bool canCancel, Func<Guid, Task>? cancelCallback)
    {
        WakeRequestId = dto.WakeRequestId;
        State = string.IsNullOrWhiteSpace(dto.State) ? "Unknown" : dto.State;
        Reason = string.IsNullOrWhiteSpace(dto.Reason) ? "No reason recorded." : dto.Reason;
        RequestedBySid = string.IsNullOrWhiteSpace(dto.RequestedBySid) ? "Unknown" : dto.RequestedBySid;
        CreatedLocalText = dto.CreatedAtUtc.ToLocalTime().ToString("g");
        HeaderText = $"{State} · {CreatedLocalText}";

        var relayPart = dto.AssignedRelayDeviceId is { } relayId
            ? $"Relay {relayId:D}"
            : "Relay unassigned";
        var statusDetail = !string.IsNullOrWhiteSpace(dto.LastMessage)
            ? dto.LastMessage
            : dto.ConfirmedAtUtc is { } confirmedAt
                ? $"Confirmed by heartbeat {confirmedAt.ToLocalTime():g}"
                : dto.SentAtUtc is { } sentAt
                    ? $"Magic packet sent {sentAt.ToLocalTime():g} (awaiting heartbeat)"
                    : $"Expires {dto.ExpiresAtUtc.ToLocalTime():g}";
        MetaText = $"By {RequestedBySid} · {relayPart} · {statusDetail}";

        var isCancellableState = string.Equals(State, "Requested", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(State, "Queued", StringComparison.OrdinalIgnoreCase);
        CancelVisibility = canCancel && isCancellableState && cancelCallback is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
        CancelCommand = cancelCallback is not null
            ? new AsyncRelayCommand(() => cancelCallback(WakeRequestId))
            : null;
        AccessibilityName = $"{HeaderText}, {Reason}, {MetaText}";
    }

    public Guid WakeRequestId { get; }
    public string State { get; }
    public string Reason { get; }
    public string RequestedBySid { get; }
    public string CreatedLocalText { get; }
    public string HeaderText { get; }
    public string MetaText { get; }
    public Visibility CancelVisibility { get; }
    public IAsyncRelayCommand? CancelCommand { get; }
    public string AccessibilityName { get; }
}

public sealed partial class WorkstationDetailViewModel : ObservableObject
{
    private const string UnknownNotReportedText = "Unknown / Not reported";
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private string _currentSiteId = string.Empty;
    private string? _currentAssignedUserSid;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteRemoteAccessAction))]
    [NotifyPropertyChangedFor(nameof(CanExecuteBreakGlassReveal))]
    [NotifyPropertyChangedFor(nameof(CanExecuteManageEscrow))]
    [NotifyPropertyChangedFor(nameof(CanExecuteRequestWake))]
    [NotifyCanExecuteChangedFor(nameof(RequestRemoteAssistanceCommand))]
    [NotifyCanExecuteChangedFor(nameof(RequestWakeCommand))]
    public partial Guid SelectedDeviceId { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "Select a workstation to inspect.";

    [ObservableProperty]
    public partial string TelemetryStatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Hostname { get; set; } = "—";

    [ObservableProperty]
    public partial string SiteIdDisplay { get; set; } = "—";

    [ObservableProperty]
    public partial string AssetNumberDisplay { get; set; } = "—";

    [ObservableProperty]
    public partial string AssignedUserDisplay { get; set; } = "—";

    [ObservableProperty]
    public partial string AgentVersionDisplay { get; set; } = "—";

    [ObservableProperty]
    public partial string EnrollmentStateDisplay { get; set; } = "—";

    [ObservableProperty]
    public partial string ConnectivityText { get; set; } = "Offline";

    [ObservableProperty]
    public partial string ConnectivityGlyph { get; set; } = "\uE711";

    [ObservableProperty]
    public partial string ConnectivityAccessibilityName { get; set; } = "Connectivity: Offline";

    [ObservableProperty]
    public partial string LastSeenLocalText { get; set; } = "Never";

    [ObservableProperty]
    public partial string CpuMetricText { get; set; } = TelemetryPresentation.UnavailableOfflineText;

    [ObservableProperty]
    public partial string MemoryMetricText { get; set; } = TelemetryPresentation.UnavailableOfflineText;

    [ObservableProperty]
    public partial string GpuMetricText { get; set; } = TelemetryPresentation.UnavailableOfflineText;

    [ObservableProperty]
    public partial string DiskMetricText { get; set; } = TelemetryPresentation.UnavailableOfflineText;

    [ObservableProperty]
    public partial string TelemetrySampledLocalText { get; set; } = "No sample recorded";

    [ObservableProperty]
    public partial string ProcessSnapshotHeaderText { get; set; } = "Running Processes";

    [ObservableProperty]
    public partial Visibility EmptySessionsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyVolumesVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyProcessesVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial string HistoryStatusMessage { get; set; } = "No 24h history loaded.";

    [ObservableProperty]
    public partial Visibility EmptyTrendBucketsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyRecentAuditVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial string HardwareStatusMessage { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string HardwareCpuSummaryText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string HardwareMemorySummaryText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string HardwareGpuSummaryText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string HardwareDiskBoardSummaryText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string HardwareObservedLocalText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial Visibility EmptyHardwareChangesVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial string OsComplianceStatusText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string OsComplianceGlyph { get; set; } = "\uE9CE";

    [ObservableProperty]
    public partial string OsBuildEditionText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string OsBitLockerSummaryText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string OsComplianceReasonText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string OsEvaluatedLocalText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string HealthOverallStatusText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string HealthOverallGlyph { get; set; } = "\uE9CE";

    [ObservableProperty]
    public partial string HealthStatusSummaryText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string HealthWarningsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Visibility HealthWarningsVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility EmptyHealthEventsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteBreakGlassReveal))]
    public partial bool HasEscrowedCredential { get; set; }

    [ObservableProperty]
    public partial string EscrowedAccountUsername { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EscrowStatusText { get; set; } = "Not Escrowed";

    [ObservableProperty]
    public partial string RemoteAccessScopeNote { get; set; } = "Select a workstation to evaluate LAN RDP and break-glass custody permissions.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RequestRdpVisibility))]
    [NotifyPropertyChangedFor(nameof(CanExecuteRemoteAccessAction))]
    [NotifyCanExecuteChangedFor(nameof(RequestRemoteAssistanceCommand))]
    public partial bool CanRequestRdp { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BreakGlassCustodyVisibility))]
    [NotifyPropertyChangedFor(nameof(CanExecuteBreakGlassReveal))]
    public partial bool CanAccessBreakGlass { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ManageEscrowVisibility))]
    [NotifyPropertyChangedFor(nameof(CanExecuteManageEscrow))]
    public partial bool CanManageEscrow { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteRemoteAccessAction))]
    [NotifyPropertyChangedFor(nameof(CanExecuteBreakGlassReveal))]
    [NotifyPropertyChangedFor(nameof(CanExecuteManageEscrow))]
    [NotifyCanExecuteChangedFor(nameof(RequestRemoteAssistanceCommand))]
    public partial bool IsRemoteAccessBusy { get; set; }

    [ObservableProperty]
    public partial string RemoteAssistanceReason { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoteAssistanceInvitationVisibility))]
    public partial string RemoteAssistanceInvitationCommand { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RemoteAssistanceConsentWarningText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RemoteAssistanceExpiryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsRemoteAccessFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity RemoteAccessFeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string RemoteAccessFeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RemoteAccessFeedbackMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteRequestWake))]
    [NotifyCanExecuteChangedFor(nameof(RequestWakeCommand))]
    public partial bool CanRequestWake { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteRequestWake))]
    [NotifyCanExecuteChangedFor(nameof(RequestWakeCommand))]
    public partial bool IsWakeBusy { get; set; }

    [ObservableProperty]
    public partial string WakeScopeNote { get; set; } = "Select a workstation to inspect Wake on LAN capability and recent wake requests.";

    [ObservableProperty]
    public partial string WakeApprovalStatusText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string WakeMacAddressText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string WakeSubnetText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string WakePowerStatesText { get; set; } = UnknownNotReportedText;

    [ObservableProperty]
    public partial string WakeReason { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Visibility EmptyWakeRequestsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial bool IsWakeFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity WakeFeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string WakeFeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string WakeFeedbackMessage { get; set; } = string.Empty;

    public Visibility RequestRdpVisibility => CanRequestRdp ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BreakGlassCustodyVisibility => CanAccessBreakGlass ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ManageEscrowVisibility => CanManageEscrow ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RemoteAssistanceInvitationVisibility =>
        string.IsNullOrWhiteSpace(RemoteAssistanceInvitationCommand) ? Visibility.Collapsed : Visibility.Visible;

    public bool CanExecuteRemoteAccessAction =>
        CanRequestRdp && SelectedDeviceId != Guid.Empty && !IsRemoteAccessBusy;

    public bool CanExecuteBreakGlassReveal =>
        CanAccessBreakGlass && SelectedDeviceId != Guid.Empty && HasEscrowedCredential && !IsRemoteAccessBusy;

    public bool CanExecuteManageEscrow =>
        CanManageEscrow && SelectedDeviceId != Guid.Empty && !IsRemoteAccessBusy;

    public bool CanExecuteRequestWake =>
        CanRequestWake && SelectedDeviceId != Guid.Empty && !IsWakeBusy;

    public ObservableCollection<SessionItemViewModel> ActiveSessions { get; } = [];
    public ObservableCollection<VolumeItemViewModel> Volumes { get; } = [];
    public ObservableCollection<ProcessItemViewModel> Processes { get; } = [];
    public ObservableCollection<TelemetryTrendBucketItemViewModel> TelemetryTrendBuckets { get; } = [];
    public ObservableCollection<AuditEventItemViewModel> RecentAuditEvents { get; } = [];
    public ObservableCollection<HardwareChangeItemViewModel> HardwareChanges { get; } = [];
    public ObservableCollection<HealthEventItemViewModel> HealthEvents { get; } = [];
    public ObservableCollection<WakeRequestItemViewModel> WakeRequests { get; } = [];

    public WorkstationDetailViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
    }

    [RelayCommand]
    public Task RefreshAsync() => SelectedDeviceId != Guid.Empty
        ? LoadAsync(SelectedDeviceId)
        : Task.CompletedTask;

    public async Task LoadAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        SelectedDeviceId = deviceId;
        IsRemoteAccessFeedbackOpen = false;
        IsWakeFeedbackOpen = false;

        if (!_mainViewModel.CanNavigateTo(MainViewModel.PageKeys.WorkstationDetail))
        {
            ClearDetails();
            StatusMessage = "Access restricted: Supervisor, Administrator, or Auditor role required.";
            TelemetryStatusMessage = "Unauthorized.";
            return;
        }

        if (deviceId == Guid.Empty)
        {
            ClearDetails();
            StatusMessage = "No workstation selected.";
            return;
        }

        IsLoading = true;
        StatusMessage = "Loading workstation detail and telemetry...";
        TelemetryStatusMessage = "Fetching latest telemetry...";

        try
        {
            var detailTask = _apiClient.GetWorkstationDetailAsync(deviceId, cancellationToken);
            var telemetryTask = _apiClient.GetWorkstationTelemetryAsync(deviceId, 60, cancellationToken);
            var escrowTask = _apiClient.GetEscrowCredentialStatusAsync(deviceId, cancellationToken);
            var historyTask = _apiClient.GetWorkstationHistoryAsync(deviceId, hours: 24, bucketMinutes: 60, cancellationToken);
            var hardwareTask = _apiClient.GetWorkstationHardwareAsync(deviceId, cancellationToken);
            var osTask = _apiClient.GetWorkstationOsAsync(deviceId, cancellationToken);
            var healthTask = _apiClient.GetWorkstationHealthAsync(deviceId, cancellationToken);
            var wakeCapabilityTask = _apiClient.GetWakeCapabilityAsync(deviceId, cancellationToken);
            var wakeRequestsTask = _apiClient.GetWakeRequestsAsync(deviceId, cancellationToken);
            await Task.WhenAll(
                detailTask,
                telemetryTask,
                escrowTask,
                historyTask,
                hardwareTask,
                osTask,
                healthTask,
                wakeCapabilityTask,
                wakeRequestsTask);

            var detailResult = detailTask.Result;
            var telemetryResult = telemetryTask.Result;
            var escrowResult = escrowTask.Result;
            var historyResult = historyTask.Result;
            var hardwareResult = hardwareTask.Result;
            var osResult = osTask.Result;
            var healthResult = healthTask.Result;
            var wakeCapabilityResult = wakeCapabilityTask.Result;
            var wakeRequestsResult = wakeRequestsTask.Result;

            if (!detailResult.IsSuccess || detailResult.Value is null)
            {
                ClearDetails();
                StatusMessage = detailResult.ErrorMessage ?? "Unable to load workstation detail.";

                if (detailResult.ErrorKind == ApiErrorKind.Forbidden)
                {
                    _mainViewModel.ReportBanner(
                        ConnectivityBannerState.PermissionDenied,
                        "Workstation Access Denied",
                        StatusMessage);
                }
                else if (detailResult.ErrorKind == ApiErrorKind.Unauthorized)
                {
                    _mainViewModel.ReportBanner(
                        ConnectivityBannerState.AuthError,
                        "Authentication Required",
                        StatusMessage);
                }

                return;
            }

            var detail = detailResult.Value;
            var telemetry = telemetryResult.IsSuccess ? telemetryResult.Value : null;

            _currentSiteId = detail.SiteId;
            _currentAssignedUserSid = detail.AssignedUserSid;

            Hostname = detail.Hostname;
            SiteIdDisplay = detail.SiteId;
            AssetNumberDisplay = string.IsNullOrWhiteSpace(detail.AssetNumber) ? "Unassigned" : detail.AssetNumber;
            AssignedUserDisplay = string.IsNullOrWhiteSpace(detail.AssignedUserSid) ? "Unassigned" : detail.AssignedUserSid;
            AgentVersionDisplay = string.IsNullOrWhiteSpace(detail.AgentVersion) ? "Unknown" : detail.AgentVersion;
            EnrollmentStateDisplay = detail.EnrollmentState;

            var lastSeenUtc = telemetry?.LastSeenUtc ?? detail.LastSeenUtc;
            LastSeenLocalText = TelemetryPresentation.FormatLastSeenLocal(lastSeenUtc);

            var connectivity = TelemetryPresentation.ParseConnectivity(
                telemetry?.ConnectivityState ?? detail.ConnectivityState,
                lastSeenUtc);
            ConnectivityText = TelemetryPresentation.GetConnectivityText(connectivity);
            ConnectivityGlyph = TelemetryPresentation.GetConnectivityGlyph(connectivity);
            ConnectivityAccessibilityName = $"Connectivity: {ConnectivityText}, Last seen {LastSeenLocalText}";

            ActiveSessions.Clear();
            foreach (var session in detail.ActiveSessions)
            {
                ActiveSessions.Add(new SessionItemViewModel(session));
            }
            EmptySessionsVisibility = ActiveSessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var isOffline = connectivity == ConnectivityState.Offline;
            ApplyTelemetry(telemetry, telemetryResult, isOffline);
            UpdateRolePermissions();
            ApplyEscrowStatus(escrowResult);
            ApplyHistory(historyResult);
            ApplyHardware(hardwareResult);
            ApplyOs(osResult);
            ApplyHealth(healthResult);
            ApplyWakeCapability(wakeCapabilityResult);
            ApplyWakeRequests(wakeRequestsResult);
            StatusMessage = $"Loaded {detail.Hostname} ({ConnectivityText}).";
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<ApiResult<RdpAuthorizationResponse>> RequestRdpAsync(
        string reason,
        bool useEscrowedCredential,
        CancellationToken cancellationToken = default)
    {
        if (SelectedDeviceId == Guid.Empty)
        {
            return ApiResult<RdpAuthorizationResponse>.Failure(ApiErrorKind.BadRequest, "No workstation selected.");
        }

        IsRemoteAccessBusy = true;
        try
        {
            return await _apiClient.RequestRdpAsync(
                SelectedDeviceId,
                new RdpRequest(reason.Trim(), useEscrowedCredential),
                cancellationToken);
        }
        finally
        {
            IsRemoteAccessBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteRemoteAccessAction))]
    public async Task RequestRemoteAssistanceAsync()
    {
        RemoteAssistanceInvitationCommand = string.Empty;
        RemoteAssistanceConsentWarningText = string.Empty;
        RemoteAssistanceExpiryText = string.Empty;

        if (SelectedDeviceId == Guid.Empty)
        {
            SetRemoteAccessFeedback(InfoBarSeverity.Warning, "No Workstation Selected", "Select a workstation first.");
            return;
        }

        if (!CanRequestRdp)
        {
            SetRemoteAccessFeedback(InfoBarSeverity.Error, "Permission Denied", "Your role cannot initiate Remote Assistance for this site.");
            return;
        }

        var trimmedReason = RemoteAssistanceReason?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedReason))
        {
            SetRemoteAccessFeedback(
                InfoBarSeverity.Warning,
                "Operational Reason Required",
                "Enter an operational reason in the Remote Assistance reason field before requesting a user-consented session.");
            return;
        }

        IsRemoteAccessBusy = true;
        try
        {
            var result = await _apiClient.RequestRemoteAssistanceAsync(
                SelectedDeviceId,
                new RemoteAssistanceOfferRequest(trimmedReason, RequireUserConsent: true));

            if (!result.IsSuccess || result.Value is null)
            {
                SetRemoteAccessFeedback(
                    InfoBarSeverity.Error,
                    "Remote Assistance Request Failed",
                    result.ErrorMessage ?? "Hive server rejected the Remote Assistance request.");
                return;
            }

            var offer = result.Value;
            if (!offer.Allowed)
            {
                var denyReason = string.IsNullOrWhiteSpace(offer.DenyReason) ? "policy_denied" : offer.DenyReason;
                var detail = offer.Warnings.Count > 0
                    ? $"{denyReason} — {string.Join(" ", offer.Warnings)}"
                    : $"Denied fail-closed ({denyReason}).";
                SetRemoteAccessFeedback(
                    InfoBarSeverity.Warning,
                    "Remote Assistance Denied (Fail-Closed)",
                    detail);
                return;
            }

            if (string.IsNullOrWhiteSpace(offer.InvitationCommand))
            {
                SetRemoteAccessFeedback(
                    InfoBarSeverity.Error,
                    "Invalid Remote Assistance Response",
                    "Server authorized Remote Assistance without returning a valid invitation command.");
                return;
            }

            var warningsText = offer.Warnings.Count > 0
                ? string.Join(" ", offer.Warnings)
                : "Collaborative Remote Assistance requires interactive consent from the signed-in workstation user.";

            RemoteAssistanceInvitationCommand = offer.InvitationCommand;
            RemoteAssistanceConsentWarningText = warningsText;
            RemoteAssistanceExpiryText = $"Mode: {offer.Mode} · Expires {offer.ExpiresAtUtc.ToLocalTime():g}";

            SetRemoteAccessFeedback(
                InfoBarSeverity.Success,
                "Collaborative Remote Assistance Ready (User-Consented)",
                $"Command: {offer.InvitationCommand} — {warningsText}");
        }
        finally
        {
            IsRemoteAccessBusy = false;
        }
    }

    public async Task<ApiResult<RevealEscrowCredentialResponse>> RevealEscrowCredentialAsync(
        string reason,
        string purpose,
        CancellationToken cancellationToken = default)
    {
        if (SelectedDeviceId == Guid.Empty)
        {
            return ApiResult<RevealEscrowCredentialResponse>.Failure(ApiErrorKind.BadRequest, "No workstation selected.");
        }

        IsRemoteAccessBusy = true;
        try
        {
            return await _apiClient.RevealEscrowCredentialAsync(
                SelectedDeviceId,
                new RevealEscrowCredentialRequest(reason.Trim(), purpose),
                cancellationToken);
        }
        finally
        {
            IsRemoteAccessBusy = false;
        }
    }

    public async Task<ApiResult<EscrowCredentialStatusDto>> UpsertEscrowCredentialAsync(
        string accountUsername,
        string password,
        string? notes = null,
        CancellationToken cancellationToken = default)
    {
        if (SelectedDeviceId == Guid.Empty)
        {
            return ApiResult<EscrowCredentialStatusDto>.Failure(ApiErrorKind.BadRequest, "No workstation selected.");
        }

        IsRemoteAccessBusy = true;
        try
        {
            var result = await _apiClient.UpsertEscrowCredentialAsync(
                SelectedDeviceId,
                new UpsertEscrowCredentialRequest(
                    accountUsername.Trim(),
                    password,
                    string.IsNullOrWhiteSpace(notes) ? null : notes.Trim()),
                cancellationToken);

            if (result.IsSuccess && result.Value is not null)
            {
                ApplyEscrowStatus(result);
            }

            return result;
        }
        finally
        {
            IsRemoteAccessBusy = false;
        }
    }

    public void SetRemoteAccessFeedback(InfoBarSeverity severity, string title, string message)
    {
        RemoteAccessFeedbackSeverity = severity;
        RemoteAccessFeedbackTitle = title;
        RemoteAccessFeedbackMessage = message;
        IsRemoteAccessFeedbackOpen = true;
    }

    public void SetWakeFeedback(InfoBarSeverity severity, string title, string message)
    {
        WakeFeedbackSeverity = severity;
        WakeFeedbackTitle = title;
        WakeFeedbackMessage = message;
        IsWakeFeedbackOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteRequestWake))]
    public async Task RequestWakeAsync()
    {
        if (SelectedDeviceId == Guid.Empty)
        {
            SetWakeFeedback(InfoBarSeverity.Warning, "No Workstation Selected", "Select a workstation first.");
            return;
        }

        if (!CanRequestWake)
        {
            SetWakeFeedback(
                InfoBarSeverity.Error,
                "Permission Denied",
                "Your role cannot request Wake on LAN for this site.");
            return;
        }

        var trimmedReason = WakeReason?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedReason))
        {
            SetWakeFeedback(
                InfoBarSeverity.Warning,
                "Operational Reason Required",
                "Enter a wake reason before dispatching a Wake on LAN request.");
            return;
        }

        IsWakeBusy = true;
        try
        {
            var result = await _apiClient.RequestWakeAsync(
                SelectedDeviceId,
                new CreateWakeRequest(trimmedReason));

            if (!result.IsSuccess || result.Value is null)
            {
                SetWakeFeedback(
                    InfoBarSeverity.Error,
                    "Wake on LAN Request Rejected",
                    result.ErrorMessage ?? "Hive server rejected the Wake on LAN request.");
                return;
            }

            WakeReason = string.Empty;
            var wake = result.Value;
            var relayText = wake.AssignedRelayDeviceId is { } relayId
                ? $"Assigned relay: {relayId:D}."
                : "Awaiting eligible wired relay pickup.";

            SetWakeFeedback(
                InfoBarSeverity.Success,
                $"Wake Request {wake.State}",
                $"Request {wake.WakeRequestId:D} queued ({relayText}). Power-on is confirmed only after an authenticated workstation heartbeat arrives.");

            var refreshRequests = await _apiClient.GetWakeRequestsAsync(SelectedDeviceId);
            ApplyWakeRequests(refreshRequests);
        }
        finally
        {
            IsWakeBusy = false;
        }
    }

    private async Task CancelWakeRequestAsync(Guid wakeRequestId)
    {
        if (SelectedDeviceId == Guid.Empty || IsWakeBusy)
        {
            return;
        }

        IsWakeBusy = true;
        try
        {
            var result = await _apiClient.CancelWakeRequestAsync(wakeRequestId);
            if (!result.IsSuccess || result.Value is null)
            {
                SetWakeFeedback(
                    InfoBarSeverity.Error,
                    "Cancel Wake Request Failed",
                    result.ErrorMessage ?? "Hive server could not cancel the wake request.");
                return;
            }

            SetWakeFeedback(
                InfoBarSeverity.Informational,
                "Wake Request Cancelled",
                $"Wake request {result.Value.WakeRequestId:D} is now {result.Value.State}.");

            var refreshRequests = await _apiClient.GetWakeRequestsAsync(SelectedDeviceId);
            ApplyWakeRequests(refreshRequests);
        }
        finally
        {
            IsWakeBusy = false;
        }
    }

    private void UpdateRolePermissions()
    {
        var actor = BuildCurrentActor();
        if (actor is null || string.IsNullOrWhiteSpace(_currentSiteId))
        {
            CanRequestRdp = false;
            CanAccessBreakGlass = false;
            CanManageEscrow = false;
            CanRequestWake = false;
            RemoteAccessScopeNote = "Remote access and break-glass custody permissions are unavailable.";
            WakeScopeNote = "Wake on LAN permissions are unavailable.";
            return;
        }

        CanRequestRdp = ScopeAuthorizationService.CanRequestRdp(actor, _currentSiteId);
        CanAccessBreakGlass = ScopeAuthorizationService.CanAccessBreakGlassCredential(actor, _currentSiteId);
        CanManageEscrow = ScopeAuthorizationService.CanEscrowWorkstationCredential(
            actor,
            _currentSiteId,
            _currentAssignedUserSid);
        CanRequestWake = ScopeAuthorizationService.CanRequestWake(actor, _currentSiteId);

        WakeScopeNote = CanRequestWake
            ? "Requires an admin-approved wired MAC/subnet capability and an active online wired relay in the same site/subnet."
            : "No Wake on LAN request permission for your role in this site (Administrator, Supervisor, or RemoteAccess required).";

        if (!CanRequestRdp && !CanAccessBreakGlass && !CanManageEscrow)
        {
            RemoteAccessScopeNote = "No LAN RDP or break-glass custody permissions for your role in this site.";
        }
        else if (!CanAccessBreakGlass)
        {
            RemoteAccessScopeNote = "Break-glass reveal and assisted RDP require explicit BreakGlassCustodian custody in this site.";
        }
        else
        {
            RemoteAccessScopeNote = "All RDP launches, escrow updates, and break-glass reveals are strictly reason-audited.";
        }
    }

    private void ApplyEscrowStatus(ApiResult<EscrowCredentialStatusDto> escrowResult)
    {
        if (!escrowResult.IsSuccess || escrowResult.Value is null)
        {
            HasEscrowedCredential = false;
            EscrowedAccountUsername = string.Empty;
            EscrowStatusText = escrowResult.ErrorKind == ApiErrorKind.Forbidden
                ? "Restricted (Custodian, Administrator, or assigned user required)"
                : "Not Escrowed";
            return;
        }

        var status = escrowResult.Value;
        if (status.HasEscrowedCredential)
        {
            HasEscrowedCredential = true;
            EscrowedAccountUsername = status.AccountUsername ?? string.Empty;
            var userLabel = string.IsNullOrWhiteSpace(status.AccountUsername) ? "unknown user" : status.AccountUsername;
            var updatedLocal = status.UpdatedAtUtc is { } utc
                ? utc.ToLocalTime().ToString("g")
                : "unknown time";
            EscrowStatusText = $"Escrowed ({userLabel}, updated {updatedLocal})";
        }
        else
        {
            HasEscrowedCredential = false;
            EscrowedAccountUsername = string.Empty;
            EscrowStatusText = "Not Escrowed";
        }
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

    private void ApplyTelemetry(
        DeviceTelemetryResponse? telemetry,
        ApiResult<DeviceTelemetryResponse> telemetryResult,
        bool isOffline)
    {
        Volumes.Clear();
        Processes.Clear();

        if (telemetry is null)
        {
            CpuMetricText = isOffline ? TelemetryPresentation.UnavailableOfflineText : TelemetryPresentation.UnsupportedUnknownText;
            MemoryMetricText = isOffline ? TelemetryPresentation.UnavailableOfflineText : TelemetryPresentation.UnsupportedUnknownText;
            GpuMetricText = isOffline ? TelemetryPresentation.UnavailableOfflineText : TelemetryPresentation.UnsupportedUnknownText;
            DiskMetricText = isOffline ? TelemetryPresentation.UnavailableOfflineText : TelemetryPresentation.UnsupportedUnknownText;
            TelemetrySampledLocalText = "No telemetry available";
            ProcessSnapshotHeaderText = "Running Processes";
            TelemetryStatusMessage = telemetryResult.ErrorMessage ?? "Telemetry endpoint unavailable.";
            EmptyVolumesVisibility = Visibility.Visible;
            EmptyProcessesVisibility = Visibility.Visible;
            return;
        }

        var latest = telemetry.LatestSample;
        CpuMetricText = TelemetryPresentation.FormatPercentMetric(latest?.CpuPercent, isOffline);
        MemoryMetricText = TelemetryPresentation.FormatMemoryMetric(latest, isOffline);
        GpuMetricText = TelemetryPresentation.FormatPercentMetric(latest?.GpuPercent, isOffline);
        DiskMetricText = TelemetryPresentation.FormatPercentMetric(latest?.DiskActivePercent, isOffline);

        TelemetrySampledLocalText = latest is not null
            ? $"Sampled {latest.SampledAtUtc.ToLocalTime():g}"
            : "No metric sample recorded yet";

        foreach (var vol in telemetry.Volumes)
        {
            Volumes.Add(new VolumeItemViewModel(vol));
        }

        if (telemetry.LatestProcessSnapshot is { } snapshot)
        {
            ProcessSnapshotHeaderText = $"Running Processes (sampled {snapshot.SampledAtUtc.ToLocalTime():g})";
            foreach (var proc in snapshot.Processes
                         .OrderByDescending(p => p.WorkingSetBytes)
                         .ThenBy(p => p.Pid))
            {
                Processes.Add(new ProcessItemViewModel(proc));
            }
        }
        else
        {
            ProcessSnapshotHeaderText = "Running Processes";
        }

        EmptyVolumesVisibility = Volumes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyProcessesVisibility = Processes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        TelemetryStatusMessage = isOffline
            ? "Workstation is offline; live CPU/RAM/GPU/Disk metrics are unavailable."
            : latest is not null
                ? $"Showing telemetry ({telemetry.RecentSamples.Count} recent sample(s))."
                : "Connected, awaiting first telemetry sample.";
    }

    private void ApplyHistory(ApiResult<WorkstationHistoryResponse> historyResult)
    {
        TelemetryTrendBuckets.Clear();
        RecentAuditEvents.Clear();

        if (!historyResult.IsSuccess || historyResult.Value is null)
        {
            HistoryStatusMessage = historyResult.ErrorMessage ?? "24h telemetry trend and audit history unavailable.";
            EmptyTrendBucketsVisibility = Visibility.Visible;
            EmptyRecentAuditVisibility = Visibility.Visible;
            return;
        }

        var history = historyResult.Value;
        foreach (var bucket in history.TelemetryBuckets)
        {
            TelemetryTrendBuckets.Add(new TelemetryTrendBucketItemViewModel(bucket));
        }

        foreach (var audit in history.RecentAuditEvents)
        {
            RecentAuditEvents.Add(new AuditEventItemViewModel(audit));
        }

        EmptyTrendBucketsVisibility = TelemetryTrendBuckets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyRecentAuditVisibility = RecentAuditEvents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryStatusMessage =
            $"Last {history.RangeHours}h ({history.BucketMinutes}m buckets): {TelemetryTrendBuckets.Count} bucket(s), {RecentAuditEvents.Count} recent audit event(s).";
    }

    private void ApplyHardware(ApiResult<WorkstationHardwareResponse> hardwareResult)
    {
        HardwareChanges.Clear();

        if (!hardwareResult.IsSuccess || hardwareResult.Value is null)
        {
            HardwareStatusMessage = hardwareResult.StatusCode == HttpStatusCode.NotFound
                ? UnknownNotReportedText
                : hardwareResult.ErrorMessage ?? UnknownNotReportedText;
            HardwareCpuSummaryText = UnknownNotReportedText;
            HardwareMemorySummaryText = UnknownNotReportedText;
            HardwareGpuSummaryText = UnknownNotReportedText;
            HardwareDiskBoardSummaryText = UnknownNotReportedText;
            HardwareObservedLocalText = UnknownNotReportedText;
            EmptyHardwareChangesVisibility = Visibility.Visible;
            return;
        }

        var hardware = hardwareResult.Value;
        var obs = hardware.LatestObservation;
        if (obs is null)
        {
            HardwareStatusMessage = UnknownNotReportedText;
            HardwareCpuSummaryText = UnknownNotReportedText;
            HardwareMemorySummaryText = UnknownNotReportedText;
            HardwareGpuSummaryText = UnknownNotReportedText;
            HardwareDiskBoardSummaryText = UnknownNotReportedText;
            HardwareObservedLocalText = UnknownNotReportedText;
        }
        else
        {
            HardwareCpuSummaryText = obs.Cpu is { } cpu
                ? $"{cpu.Name} ({cpu.PhysicalCores}P/{cpu.LogicalCores}L)"
                : UnknownNotReportedText;

            HardwareMemorySummaryText = obs.Memory is { } mem
                ? mem.SlotCount is > 0 && mem.ConfiguredSpeedMhz is > 0
                    ? $"{TelemetryPresentation.FormatBytes(mem.TotalBytes)} ({mem.SlotCount} slots @ {mem.ConfiguredSpeedMhz} MHz)"
                    : TelemetryPresentation.FormatBytes(mem.TotalBytes)
                : UnknownNotReportedText;

            HardwareGpuSummaryText = obs.Gpus.Count > 0
                ? obs.Gpus.Count == 1
                    ? obs.Gpus[0].Name
                    : $"{obs.Gpus[0].Name} (+{obs.Gpus.Count - 1} more)"
                : UnknownNotReportedText;

            var boardText = obs.SystemBoard is { } board
                ? string.Join(" ", new[] { board.Manufacturer, board.Model }.Where(static s => !string.IsNullOrWhiteSpace(s)))
                : string.Empty;
            var tpmText = obs.SystemBoard?.TpmReady == true
                ? "TPM Ready"
                : obs.SystemBoard?.TpmPresent == true
                    ? "TPM Present"
                    : "TPM Unknown";
            HardwareDiskBoardSummaryText = obs.ManagedDisks.Count > 0 || !string.IsNullOrWhiteSpace(boardText)
                ? $"{obs.ManagedDisks.Count} disk(s) · {(string.IsNullOrWhiteSpace(boardText) ? "Board Unknown" : boardText)} ({tpmText})"
                : UnknownNotReportedText;

            HardwareObservedLocalText = $"Observed {obs.ObservedAtUtc.ToLocalTime():g} · {obs.Source} ({obs.Confidence})";
            HardwareStatusMessage = $"Inventory snapshot recorded ({hardware.RecentChanges.Count} recent change(s)).";
        }

        foreach (var change in hardware.RecentChanges.OrderByDescending(static c => c.DetectedAtUtc).Take(20))
        {
            HardwareChanges.Add(new HardwareChangeItemViewModel(change));
        }

        EmptyHardwareChangesVisibility = HardwareChanges.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyOs(ApiResult<WorkstationOsResponse> osResult)
    {
        if (!osResult.IsSuccess || osResult.Value is null)
        {
            OsComplianceStatusText = UnknownNotReportedText;
            OsComplianceGlyph = "\uE9CE";
            OsBuildEditionText = UnknownNotReportedText;
            OsBitLockerSummaryText = UnknownNotReportedText;
            OsComplianceReasonText = osResult.StatusCode == HttpStatusCode.NotFound
                ? UnknownNotReportedText
                : osResult.ErrorMessage ?? UnknownNotReportedText;
            OsEvaluatedLocalText = UnknownNotReportedText;
            return;
        }

        var os = osResult.Value;
        OsComplianceStatusText = string.IsNullOrWhiteSpace(os.ComplianceStatus)
            ? UnknownNotReportedText
            : os.ComplianceStatus;
        OsComplianceGlyph = os.ComplianceStatus switch
        {
            nameof(WindowsOsComplianceStatus.Compliant) => "\uE73E",
            nameof(WindowsOsComplianceStatus.Outdated) or nameof(WindowsOsComplianceStatus.AheadUnapproved) => "\uE7BA",
            nameof(WindowsOsComplianceStatus.PolicyConflict) => "\uE783",
            nameof(WindowsOsComplianceStatus.Exempt) => "\uE72E",
            _ => "\uE9CE"
        };

        if (os.LatestObservation is { } obs)
        {
            var edition = string.IsNullOrWhiteSpace(obs.Edition) ? "Windows" : obs.Edition;
            var version = string.IsNullOrWhiteSpace(obs.DisplayVersion) ? string.Empty : $" {obs.DisplayVersion}";
            var arch = string.IsNullOrWhiteSpace(obs.Architecture) ? string.Empty : $" ({obs.Architecture})";
            var build = obs.BuildNumber is { } b && obs.Ubr is { } u
                ? $"Build {b}.{u}"
                : "Build Unknown";
            OsBuildEditionText = $"{edition}{version}{arch} · {build}";

            var sanitizedBitLocker = WindowsOsPolicyEvaluator.SanitizeBitLockerStatus(obs.BitLockerStatus);
            var rebootText = obs.PendingRestart == true
                ? "Reboot Pending"
                : obs.PendingRestart == false
                    ? "No Reboot Pending"
                    : "Reboot Unknown";
            OsBitLockerSummaryText = $"BitLocker: {sanitizedBitLocker} · {rebootText} · {obs.ObservedKbs.Count} KB(s)";
        }
        else
        {
            OsBuildEditionText = UnknownNotReportedText;
            OsBitLockerSummaryText = UnknownNotReportedText;
        }

        OsComplianceReasonText = string.IsNullOrWhiteSpace(os.ComplianceReason)
            ? UnknownNotReportedText
            : os.ComplianceReason;
        OsEvaluatedLocalText = $"Evaluated {os.EvaluatedAtUtc.ToLocalTime():g}";
    }

    private void ApplyHealth(ApiResult<WorkstationHealthResponse> healthResult)
    {
        HealthEvents.Clear();

        if (!healthResult.IsSuccess || healthResult.Value is null)
        {
            HealthOverallStatusText = UnknownNotReportedText;
            HealthOverallGlyph = "\uE9CE";
            HealthStatusSummaryText = healthResult.StatusCode == HttpStatusCode.NotFound
                ? UnknownNotReportedText
                : healthResult.ErrorMessage ?? UnknownNotReportedText;
            HealthWarningsText = string.Empty;
            HealthWarningsVisibility = Visibility.Collapsed;
            EmptyHealthEventsVisibility = Visibility.Visible;
            return;
        }

        var health = healthResult.Value;
        HealthOverallStatusText = string.IsNullOrWhiteSpace(health.OverallHealthStatus)
            ? UnknownNotReportedText
            : health.OverallHealthStatus;
        HealthOverallGlyph = HealthOverallStatusText switch
        {
            "Healthy" => "\uE73E",
            "Warning" => "\uE7BA",
            "Critical" => "\uE783",
            _ => "\uE9CE"
        };

        var gapText = health.HasRecentLogGap ? "Recent log gap detected" : "No recent log gap";
        HealthStatusSummaryText = $"{gapText} · {health.RecentEvents.Count} recent sanitized event(s)";

        if (health.ActiveWarnings.Count > 0)
        {
            HealthWarningsText = string.Join(" • ", health.ActiveWarnings);
            HealthWarningsVisibility = Visibility.Visible;
        }
        else
        {
            HealthWarningsText = string.Empty;
            HealthWarningsVisibility = Visibility.Collapsed;
        }

        foreach (var ev in health.RecentEvents.OrderByDescending(static e => e.OccurredAtUtc).Take(20))
        {
            HealthEvents.Add(new HealthEventItemViewModel(ev));
        }

        EmptyHealthEventsVisibility = HealthEvents.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyWakeCapability(ApiResult<WakeCapabilityDto> wakeCapabilityResult)
    {
        if (!wakeCapabilityResult.IsSuccess || wakeCapabilityResult.Value is null)
        {
            WakeApprovalStatusText = wakeCapabilityResult.StatusCode == HttpStatusCode.NotFound
                ? UnknownNotReportedText
                : wakeCapabilityResult.ErrorMessage ?? UnknownNotReportedText;
            WakeMacAddressText = UnknownNotReportedText;
            WakeSubnetText = UnknownNotReportedText;
            WakePowerStatesText = UnknownNotReportedText;
            return;
        }

        var cap = wakeCapabilityResult.Value;
        WakeApprovalStatusText = cap.IsApproved
            ? cap.IsApprovedRelay
                ? "Approved (Relay Eligible)"
                : "Approved"
            : "Not Approved (Admin approval required)";

        var nicType = cap.IsWiredEthernet ? "Wired" : "Non-wired";
        var iface = string.IsNullOrWhiteSpace(cap.InterfaceName) ? nicType : $"{cap.InterfaceName} · {nicType}";
        WakeMacAddressText = string.IsNullOrWhiteSpace(cap.MacAddress)
            ? UnknownNotReportedText
            : $"{cap.MacAddress} ({iface})";

        WakeSubnetText = !string.IsNullOrWhiteSpace(cap.SubnetCidr) && !string.IsNullOrWhiteSpace(cap.BroadcastAddress)
            ? $"{cap.SubnetCidr} (Broadcast {cap.BroadcastAddress})"
            : !string.IsNullOrWhiteSpace(cap.SubnetCidr)
                ? cap.SubnetCidr
                : UnknownNotReportedText;

        var sleep = string.IsNullOrWhiteSpace(cap.SleepCapability) ? "Unknown" : cap.SleepCapability;
        var hibernate = string.IsNullOrWhiteSpace(cap.HibernateCapability) ? "Unknown" : cap.HibernateCapability;
        var shutdown = string.IsNullOrWhiteSpace(cap.ShutdownCapability) ? "Unknown" : cap.ShutdownCapability;
        WakePowerStatesText = $"Sleep: {sleep} · Hibernate: {hibernate} · Shutdown: {shutdown}";
    }

    private void ApplyWakeRequests(ApiResult<IReadOnlyList<WakeRequestDto>> wakeRequestsResult)
    {
        WakeRequests.Clear();

        if (!wakeRequestsResult.IsSuccess || wakeRequestsResult.Value is null)
        {
            EmptyWakeRequestsVisibility = Visibility.Visible;
            return;
        }

        foreach (var req in wakeRequestsResult.Value
                     .OrderByDescending(static r => r.CreatedAtUtc)
                     .Take(10))
        {
            WakeRequests.Add(new WakeRequestItemViewModel(req, CanRequestWake, CancelWakeRequestAsync));
        }

        EmptyWakeRequestsVisibility = WakeRequests.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearDetails()
    {
        _currentSiteId = string.Empty;
        _currentAssignedUserSid = null;
        Hostname = "—";
        SiteIdDisplay = "—";
        AssetNumberDisplay = "—";
        AssignedUserDisplay = "—";
        AgentVersionDisplay = "—";
        EnrollmentStateDisplay = "—";
        ConnectivityText = "Offline";
        ConnectivityGlyph = TelemetryPresentation.GetConnectivityGlyph(ConnectivityState.Offline);
        ConnectivityAccessibilityName = "Connectivity: Offline";
        LastSeenLocalText = "Never";
        CpuMetricText = TelemetryPresentation.UnavailableOfflineText;
        MemoryMetricText = TelemetryPresentation.UnavailableOfflineText;
        GpuMetricText = TelemetryPresentation.UnavailableOfflineText;
        DiskMetricText = TelemetryPresentation.UnavailableOfflineText;
        TelemetrySampledLocalText = "No sample recorded";
        ProcessSnapshotHeaderText = "Running Processes";
        HistoryStatusMessage = "No 24h history loaded.";
        HasEscrowedCredential = false;
        EscrowedAccountUsername = string.Empty;
        EscrowStatusText = "Not Escrowed";
        CanRequestRdp = false;
        CanAccessBreakGlass = false;
        CanManageEscrow = false;
        CanRequestWake = false;
        IsWakeBusy = false;
        RemoteAccessScopeNote = "Select a workstation to evaluate LAN RDP and break-glass custody permissions.";
        WakeScopeNote = "Select a workstation to inspect Wake on LAN capability and recent wake requests.";
        WakeApprovalStatusText = UnknownNotReportedText;
        WakeMacAddressText = UnknownNotReportedText;
        WakeSubnetText = UnknownNotReportedText;
        WakePowerStatesText = UnknownNotReportedText;
        WakeReason = string.Empty;
        IsWakeFeedbackOpen = false;
        RemoteAssistanceReason = string.Empty;
        RemoteAssistanceInvitationCommand = string.Empty;
        RemoteAssistanceConsentWarningText = string.Empty;
        RemoteAssistanceExpiryText = string.Empty;
        IsRemoteAccessFeedbackOpen = false;
        ActiveSessions.Clear();
        Volumes.Clear();
        Processes.Clear();
        TelemetryTrendBuckets.Clear();
        RecentAuditEvents.Clear();
        HardwareChanges.Clear();
        HealthEvents.Clear();
        WakeRequests.Clear();
        EmptySessionsVisibility = Visibility.Visible;
        EmptyVolumesVisibility = Visibility.Visible;
        EmptyProcessesVisibility = Visibility.Visible;
        EmptyTrendBucketsVisibility = Visibility.Visible;
        EmptyRecentAuditVisibility = Visibility.Visible;
        HardwareStatusMessage = UnknownNotReportedText;
        HardwareCpuSummaryText = UnknownNotReportedText;
        HardwareMemorySummaryText = UnknownNotReportedText;
        HardwareGpuSummaryText = UnknownNotReportedText;
        HardwareDiskBoardSummaryText = UnknownNotReportedText;
        HardwareObservedLocalText = UnknownNotReportedText;
        EmptyHardwareChangesVisibility = Visibility.Visible;
        OsComplianceStatusText = UnknownNotReportedText;
        OsComplianceGlyph = "\uE9CE";
        OsBuildEditionText = UnknownNotReportedText;
        OsBitLockerSummaryText = UnknownNotReportedText;
        OsComplianceReasonText = UnknownNotReportedText;
        OsEvaluatedLocalText = UnknownNotReportedText;
        HealthOverallStatusText = UnknownNotReportedText;
        HealthOverallGlyph = "\uE9CE";
        HealthStatusSummaryText = UnknownNotReportedText;
        HealthWarningsText = string.Empty;
        HealthWarningsVisibility = Visibility.Collapsed;
        EmptyHealthEventsVisibility = Visibility.Visible;
        EmptyWakeRequestsVisibility = Visibility.Visible;
    }
}
