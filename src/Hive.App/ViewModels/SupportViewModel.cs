using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Assets;
using Hive.Domain.Identity;
using Hive.Domain.Support;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public sealed class SupportTicketItemViewModel
{
    public SupportTicketItemViewModel(SupportTicketDto dto)
    {
        Dto = dto;
        TicketId = dto.TicketId;
        TicketNumber = dto.TicketNumber;
        SiteId = dto.SiteId;
        TicketType = dto.TicketType;
        Severity = dto.Severity;
        Status = dto.Status;
        ApprovalState = dto.ApprovalState;
        Title = dto.Title;
        ReporterDisplayName = string.IsNullOrWhiteSpace(dto.ReporterDisplayName)
            ? dto.ReporterUserSid
            : dto.ReporterDisplayName;
        AssignedSummary = string.IsNullOrWhiteSpace(dto.AssignedToUserSid)
            ? "Unassigned"
            : dto.AssignedToUserSid;
        RowVersionDisplay = $"v{dto.RowVersion}";
        UpdatedLocalText = dto.UpdatedAtUtc.ToLocalTime().ToString("g");
        QuantitySummary = dto.RequestedQuantity > 0
            ? $"Qty {dto.FulfilledQuantity}/{dto.RequestedQuantity}"
            : string.Empty;
        AccessibilityName =
            $"{TicketNumber}, {Title}, Type {TicketType}, Severity {Severity}, Status {Status}, Approval {ApprovalState}, Site {SiteId}";
    }

    public SupportTicketDto Dto { get; }
    public Guid TicketId { get; }
    public string TicketNumber { get; }
    public string SiteId { get; }
    public string TicketType { get; }
    public string Severity { get; }
    public string Status { get; }
    public string ApprovalState { get; }
    public string Title { get; }
    public string ReporterDisplayName { get; }
    public string AssignedSummary { get; }
    public string RowVersionDisplay { get; }
    public string UpdatedLocalText { get; }
    public string QuantitySummary { get; }
    public string AccessibilityName { get; }
}

public sealed class SupportDraftItemViewModel
{
    public SupportDraftItemViewModel(PendingSupportDraft draft)
    {
        Draft = draft;
        ClientDraftId = draft.ClientDraftId;
        Title = string.IsNullOrWhiteSpace(draft.Request.Title) ? "(Untitled Draft)" : draft.Request.Title;
        Summary = $"{draft.Request.TicketType} · {draft.Request.Severity} · Site {draft.Request.SiteId}";
        SavedLocalText = $"Saved {draft.SavedAtUtc.ToLocalTime():g}";
        ErrorText = string.IsNullOrWhiteSpace(draft.LastSyncError)
            ? (draft.AttemptCount > 0 ? $"Retry attempts: {draft.AttemptCount}" : "Queued offline (DPAPI encrypted)")
            : $"Last sync error: {draft.LastSyncError}";
    }

    public PendingSupportDraft Draft { get; }
    public string ClientDraftId { get; }
    public string Title { get; }
    public string Summary { get; }
    public string SavedLocalText { get; }
    public string ErrorText { get; }
}

public sealed class SupportCommentItemViewModel
{
    public SupportCommentItemViewModel(TicketCommentDto dto)
    {
        AuthorLabel = dto.IsInternalNote
            ? $"{dto.AuthorDisplayName} [INTERNAL NOTE]"
            : dto.AuthorDisplayName;
        TimestampText = dto.CreatedAtUtc.ToLocalTime().ToString("g");
        Body = dto.Body;
    }

    public string AuthorLabel { get; }
    public string TimestampText { get; }
    public string Body { get; }
}

public sealed class SupportAttachmentItemViewModel
{
    public SupportAttachmentItemViewModel(TicketAttachmentDto dto)
    {
        FileName = dto.FileName;
        Details = $"{dto.ContentType} · {dto.ByteLength:N0} bytes · Quarantine: {dto.QuarantineStatus}";
        HashText = $"SHA-256: {dto.Sha256Hex}";
    }

    public string FileName { get; }
    public string Details { get; }
    public string HashText { get; }
}

public sealed class SupportEventItemViewModel
{
    public SupportEventItemViewModel(TicketEventDto dto)
    {
        Header = string.IsNullOrWhiteSpace(dto.ToStatus)
            ? $"{dto.EventType} by {dto.ActorUserSid}"
            : $"{dto.EventType}: {dto.FromStatus ?? "—"} -> {dto.ToStatus} (by {dto.ActorUserSid})";
        Detail = string.IsNullOrWhiteSpace(dto.Detail) ? "—" : dto.Detail;
        TimestampText = dto.CreatedAtUtc.ToLocalTime().ToString("g");
    }

    public string Header { get; }
    public string Detail { get; }
    public string TimestampText { get; }
}

public sealed class SupportPickerChoice
{
    public SupportPickerChoice(string label, string value)
    {
        Label = label;
        Value = value;
    }

    public string Label { get; }
    public string Value { get; }
    public override string ToString() => Label;
}

public sealed partial class SupportViewModel : ObservableObject, IAuthStateResettable
{
    private readonly HiveApiClient _apiClient;
    private readonly LocalAgentIpcClient _ipcClient;
    private readonly MainViewModel _mainViewModel;
    private readonly UserSupportDraftStore _draftStore;

    private readonly List<SupportTicketDto> _allTickets = [];
    private ActorIdentity? _currentActor;
    private DiagnosticBundlePreviewDto? _rawDiagnosticCapture;
    private DiagnosticBundlePreviewDto? _sanitizedDiagnosticPreview;
    private string? _editingDraftId;

    public string[] TicketTypeOptions { get; } =
    [
        nameof(SupportTicketType.Incident),
        nameof(SupportTicketType.FaultReport),
        nameof(SupportTicketType.EquipmentRequest),
        nameof(SupportTicketType.AccessOrAccount),
        nameof(SupportTicketType.Maintenance),
        nameof(SupportTicketType.SoftwareRequest)
    ];

    public string[] SeverityFilterOptions { get; } =
    [
        "All",
        nameof(SupportTicketSeverity.Critical),
        nameof(SupportTicketSeverity.High),
        nameof(SupportTicketSeverity.Medium),
        nameof(SupportTicketSeverity.Low)
    ];

    public string[] SeverityOptions { get; } =
    [
        nameof(SupportTicketSeverity.Low),
        nameof(SupportTicketSeverity.Medium),
        nameof(SupportTicketSeverity.High),
        nameof(SupportTicketSeverity.Critical)
    ];

    public string[] StatusFilterOptions { get; } =
    [
        "All",
        nameof(SupportTicketStatus.New),
        nameof(SupportTicketStatus.Triaged),
        nameof(SupportTicketStatus.AwaitingApproval),
        nameof(SupportTicketStatus.Approved),
        nameof(SupportTicketStatus.InProgress),
        nameof(SupportTicketStatus.Fulfilled),
        nameof(SupportTicketStatus.Resolved),
        nameof(SupportTicketStatus.Closed),
        nameof(SupportTicketStatus.Rejected)
    ];

    public string[] WorkflowStatusOptions { get; } =
    [
        nameof(SupportTicketStatus.Triaged),
        nameof(SupportTicketStatus.InProgress),
        nameof(SupportTicketStatus.Resolved),
        nameof(SupportTicketStatus.Closed),
        nameof(SupportTicketStatus.Rejected)
    ];

    public string[] RequestedCategoryOptions { get; } =
    [
        nameof(AssetCategory.Workstation),
        nameof(AssetCategory.Monitor),
        nameof(AssetCategory.LabStorage),
        nameof(AssetCategory.ForensicWriteBlocker),
        nameof(AssetCategory.LicenceDongle),
        nameof(AssetCategory.MobileExtractionEquipment),
        nameof(AssetCategory.AdapterCable),
        nameof(AssetCategory.SpareHardware)
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyPropertyChangedFor(nameof(LoadingVisibility))]
    [NotifyCanExecuteChangedFor(nameof(SubmitTicketCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveDraftCommand))]
    [NotifyCanExecuteChangedFor(nameof(SyncDraftsCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddCommentCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateWorkflowCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApproveTicketCommand))]
    [NotifyCanExecuteChangedFor(nameof(RejectTicketCommand))]
    [NotifyCanExecuteChangedFor(nameof(FulfillEquipmentCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string RoleScopeSummaryText { get; set; } = "Checking permissions...";

    [ObservableProperty]
    public partial string LastRefreshedLocalText { get; set; } = "Never";

    [ObservableProperty]
    public partial bool IsFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity FeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string FeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FeedbackMessage { get; set; } = string.Empty;

    // Queue filter
    [ObservableProperty]
    public partial string FilterStatus { get; set; } = "All";

    [ObservableProperty]
    public partial string FilterSeverity { get; set; } = "All";

    [ObservableProperty]
    public partial string FilterSiteId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial SupportPickerChoice? SelectedNewAssetChoice { get; set; }

    [ObservableProperty]
    public partial SupportPickerChoice? SelectedNewDeviceChoice { get; set; }

    [ObservableProperty]
    public partial SupportPickerChoice? SelectedWorkflowAssigneeChoice { get; set; }

    [ObservableProperty]
    public partial SupportPickerChoice? SelectedFulfillUserChoice { get; set; }

    [ObservableProperty]
    public partial SupportPickerChoice? SelectedFulfillDeviceChoice { get; set; }

    [ObservableProperty]
    public partial Visibility EmptyTicketsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommentCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateWorkflowCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApproveTicketCommand))]
    [NotifyCanExecuteChangedFor(nameof(RejectTicketCommand))]
    [NotifyCanExecuteChangedFor(nameof(FulfillEquipmentCommand))]
    public partial SupportTicketItemViewModel? SelectedTicket { get; set; }

    // Capabilities & Visibilities
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitTicketCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveDraftCommand))]
    [NotifyCanExecuteChangedFor(nameof(SyncDraftsCommand))]
    public partial bool IsSignedIn { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateWorkflowCommand))]
    [NotifyCanExecuteChangedFor(nameof(FulfillEquipmentCommand))]
    public partial bool CanManageSupportQueue { get; set; }

    [ObservableProperty]
    public partial Visibility ManageQueueVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility CanAddInternalNoteVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility SelectedTicketVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility NoSelectedTicketVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility ApproveSectionVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApproveTicketCommand))]
    [NotifyCanExecuteChangedFor(nameof(RejectTicketCommand))]
    public partial bool CanApproveSelectedTicket { get; set; }

    [ObservableProperty]
    public partial Visibility SelfApprovalBlockedVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility FulfillSectionVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility PendingDraftsVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial string PendingDraftsCountText { get; set; } = "0 pending drafts";

    // Selected ticket detail text
    [ObservableProperty]
    public partial string SelectedTicketHeaderText { get; set; } = "No ticket selected";

    [ObservableProperty]
    public partial string SelectedTicketMetaText { get; set; } = "Select a support ticket from the queue to view details, comments, attachments, and workflow history.";

    [ObservableProperty]
    public partial string SelectedTicketDescriptionText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedTicketDiagnosticsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Visibility SelectedTicketDiagnosticsVisibility { get; set; } = Visibility.Collapsed;

    // Create ticket / equipment request form
    [ObservableProperty]
    public partial string NewSiteId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedTicketType { get; set; } = nameof(SupportTicketType.Incident);

    [ObservableProperty]
    public partial string SelectedSeverity { get; set; } = nameof(SupportTicketSeverity.Medium);

    [ObservableProperty]
    public partial string NewTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewDescription { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewAssetIdText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewDeviceIdText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewRequestedAssetCategory { get; set; } = nameof(AssetCategory.ForensicWriteBlocker);

    [ObservableProperty]
    public partial double NewRequestedQuantity { get; set; } = 1;

    [ObservableProperty]
    public partial Visibility EquipmentFieldsVisibility { get; set; } = Visibility.Collapsed;

    // Diagnostic bundle opt-in toggles & preview
    [ObservableProperty]
    public partial bool AttachDiagnosticBundle { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeDeviceId { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeHostname { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeOsVersion { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeAgentVersion { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeRedactedUserSid { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeNetworkSummary { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeHealthSummary { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludeRecentEventSummary { get; set; } = false;

    [ObservableProperty]
    public partial string DiagnosticPreviewSummaryText { get; set; } = "Click 'Preview Diagnostics' to capture and sanitize local workstation diagnostics before attaching.";

    [ObservableProperty]
    public partial string DiagnosticIncludedFieldsText { get; set; } = "Included: —";

    [ObservableProperty]
    public partial string DiagnosticRemovedFieldsText { get; set; } = "Removed (opt-out): —";

    // Comment, workflow, approval, fulfilment fields
    [ObservableProperty]
    public partial string NewCommentBody { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool NewCommentIsInternal { get; set; }

    [ObservableProperty]
    public partial string SelectedWorkflowTargetStatus { get; set; } = nameof(SupportTicketStatus.InProgress);

    [ObservableProperty]
    public partial string WorkflowAssignedToSid { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string WorkflowNote { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ApprovalReason { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FulfillAssetIdsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FulfillAssetRowVersionsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FulfillAssignedUserSid { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FulfillAssignedDeviceIdText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FulfillLocationLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FulfillReason { get; set; } = string.Empty;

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

    public ObservableCollection<SupportTicketItemViewModel> Tickets { get; } = [];
    public ObservableCollection<SupportDraftItemViewModel> PendingDrafts { get; } = [];
    public ObservableCollection<SupportCommentItemViewModel> SelectedTicketComments { get; } = [];
    public ObservableCollection<SupportAttachmentItemViewModel> SelectedTicketAttachments { get; } = [];
    public ObservableCollection<SupportEventItemViewModel> SelectedTicketEvents { get; } = [];
    public ObservableCollection<SupportPickerChoice> AssetPickerChoices { get; } = [];
    public ObservableCollection<SupportPickerChoice> DevicePickerChoices { get; } = [];
    public ObservableCollection<SupportPickerChoice> UserPickerChoices { get; } = [];

    public SupportViewModel(
        HiveApiClient apiClient,
        LocalAgentIpcClient ipcClient,
        MainViewModel mainViewModel,
        UserSupportDraftStore draftStore)
    {
        _apiClient = apiClient;
        _ipcClient = ipcClient;
        _mainViewModel = mainViewModel;
        _draftStore = draftStore;
    }

    public void ClearSensitiveState() => ApplyUnauthenticatedState();

    partial void OnFilterStatusChanged(string value) => ApplyTicketFilter();
    partial void OnFilterSeverityChanged(string value) => ApplyTicketFilter();
    partial void OnFilterSiteIdChanged(string value) => ApplyTicketFilter();
    partial void OnSearchQueryChanged(string value) => ApplyTicketFilter();

    partial void OnSelectedNewAssetChoiceChanged(SupportPickerChoice? value)
    {
        if (value is not null)
        {
            NewAssetIdText = value.Value;
        }
    }

    partial void OnSelectedNewDeviceChoiceChanged(SupportPickerChoice? value)
    {
        if (value is not null)
        {
            NewDeviceIdText = value.Value;
        }
    }

    partial void OnSelectedWorkflowAssigneeChoiceChanged(SupportPickerChoice? value)
    {
        if (value is not null)
        {
            WorkflowAssignedToSid = value.Value;
        }
    }

    partial void OnSelectedFulfillUserChoiceChanged(SupportPickerChoice? value)
    {
        if (value is not null)
        {
            FulfillAssignedUserSid = value.Value;
        }
    }

    partial void OnSelectedFulfillDeviceChoiceChanged(SupportPickerChoice? value)
    {
        if (value is not null)
        {
            FulfillAssignedDeviceIdText = value.Value;
        }
    }

    partial void OnSelectedTicketTypeChanged(string value)
    {
        EquipmentFieldsVisibility = string.Equals(value, nameof(SupportTicketType.EquipmentRequest), StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    partial void OnIncludeDeviceIdChanged(bool value) => RecomputeSanitizedDiagnosticPreview();
    partial void OnIncludeHostnameChanged(bool value) => RecomputeSanitizedDiagnosticPreview();
    partial void OnIncludeOsVersionChanged(bool value) => RecomputeSanitizedDiagnosticPreview();
    partial void OnIncludeAgentVersionChanged(bool value) => RecomputeSanitizedDiagnosticPreview();
    partial void OnIncludeRedactedUserSidChanged(bool value) => RecomputeSanitizedDiagnosticPreview();
    partial void OnIncludeNetworkSummaryChanged(bool value) => RecomputeSanitizedDiagnosticPreview();
    partial void OnIncludeHealthSummaryChanged(bool value) => RecomputeSanitizedDiagnosticPreview();
    partial void OnIncludeRecentEventSummaryChanged(bool value) => RecomputeSanitizedDiagnosticPreview();

    partial void OnSelectedTicketChanged(SupportTicketItemViewModel? value)
    {
        UpdateSelectedTicketView(value);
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

            IsSignedIn = true;
            _currentActor = ToActorIdentity(me);
            UpdateCapabilities(_currentActor);

            if (string.IsNullOrWhiteSpace(NewSiteId) && me.AllowedSiteIds.Count > 0)
            {
                NewSiteId = me.AllowedSiteIds[0];
            }

            ReloadPendingDrafts(me.UserSid);

            var ticketsTask = _apiClient.GetSupportTicketsAsync();
            var devicesTask = _mainViewModel.HasSupervisorScope
                ? _apiClient.GetWorkstationsAsync()
                : _apiClient.GetMyWorkstationsAsync();
            var assetsTask = _apiClient.GetAssetsAsync();
            Task<ApiResult<IReadOnlyList<UserAccountDto>>>? usersTask = CanManageSupportQueue
                ? _apiClient.GetUsersAsync()
                : null;

            if (usersTask is not null)
            {
                await Task.WhenAll(ticketsTask, devicesTask, assetsTask, usersTask);
            }
            else
            {
                await Task.WhenAll(ticketsTask, devicesTask, assetsTask);
            }

            PopulatePickers(
                devicesTask.Result.IsSuccess ? devicesTask.Result.Value : null,
                assetsTask.Result.IsSuccess ? assetsTask.Result.Value : null,
                usersTask?.Result.IsSuccess == true ? usersTask.Result.Value : null);

            var result = ticketsTask.Result;
            if (!result.IsSuccess || result.Value is null)
            {
                _allTickets.Clear();
                ApplyTicketFilter();
                SetFeedback(
                    result.ErrorKind == ApiErrorKind.Forbidden ? InfoBarSeverity.Error : InfoBarSeverity.Warning,
                    "Unable to Load Support Tickets",
                    result.ErrorMessage ?? "Failed to retrieve support tickets from Hive server.");
                return;
            }

            _allTickets.Clear();
            _allTickets.AddRange(result.Value.OrderByDescending(t => t.UpdatedAtUtc));
            ApplyTicketFilter();
            LastRefreshedLocalText = $"Updated {DateTimeOffset.Now:g}";

            if (IsFeedbackOpen && FeedbackSeverity == InfoBarSeverity.Warning)
            {
                IsFeedbackOpen = false;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CaptureDiagnosticPreviewAsync()
    {
        var userSid = _currentActor?.UserSid ?? Environment.UserName;
        var statusResult = await _ipcClient.GetStatusAsync();
        var telemetryResult = await _ipcClient.GetLocalTelemetryAsync();

        Guid? deviceId = statusResult.Value?.DeviceId;
        var agentVersion = statusResult.IsAvailable
            ? $"Connected ({statusResult.Value?.EnrollmentState ?? "Unknown"})"
            : "Local agent IPC unavailable";
        var networkSummary = statusResult.IsAvailable
            ? $"Connectivity={statusResult.Value?.ConnectivityState}, LastHeartbeat={statusResult.Value?.LastHeartbeatUtc?.ToString("u") ?? "none"}"
            : "Connectivity=Unknown (offline or agent not running)";

        var latestSample = telemetryResult.Value?.LatestSample;
        var healthSummary = latestSample is not null
            ? $"CPU={latestSample.CpuPercent:F1}%, RAM={latestSample.MemoryUsedPercent:F1}%, ProtectedMode={statusResult.Value?.ProtectedModeActive ?? false}"
            : $"ProtectedMode={statusResult.Value?.ProtectedModeActive ?? false}, PendingQueue={statusResult.Value?.PendingQueueCount ?? 0}";

        var recentEventSummary = telemetryResult.Value?.Volumes is { Count: > 0 } volumes
            ? $"Mounted volumes: {volumes.Count}; Connectivity={telemetryResult.Value.ConnectivityState}"
            : "No recent local agent telemetry events.";

        _rawDiagnosticCapture = new DiagnosticBundlePreviewDto(
            BundleId: Guid.NewGuid().ToString("N"),
            DeviceId: deviceId,
            Hostname: Environment.MachineName,
            OsVersion: Environment.OSVersion.VersionString,
            AgentVersion: agentVersion,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            RedactedUserSid: userSid,
            NetworkSummary: networkSummary,
            HealthSummary: healthSummary,
            RecentEventSummary: recentEventSummary,
            IncludedFields: new[]
            {
                "DeviceId",
                "Hostname",
                "OsVersion",
                "AgentVersion",
                "RedactedUserSid",
                "NetworkSummary",
                "HealthSummary",
                "RecentEventSummary"
            },
            RemovedFields: Array.Empty<string>());

        RecomputeSanitizedDiagnosticPreview();
    }

    [RelayCommand(CanExecute = nameof(CanExecuteDraftOrSubmit))]
    private async Task SubmitTicketAsync()
    {
        if (_currentActor is null)
        {
            SetFeedback(InfoBarSeverity.Error, "Authentication Required", "Sign in before submitting a support ticket.");
            return;
        }

        if (!TryBuildTicketRequest(out var request, out var validationError) || request is null)
        {
            SetFeedback(InfoBarSeverity.Warning, "Validation Required", validationError ?? "Complete all required ticket fields.");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _apiClient.CreateSupportTicketAsync(request);
            if (!result.IsSuccess || result.Value is null)
            {
                if (result.ErrorKind == ApiErrorKind.Offline)
                {
                    var saved = _draftStore.SaveDraft(_currentActor.UserSid, request);
                    ReloadPendingDrafts(_currentActor.UserSid);
                    ClearCreateForm();
                    SetFeedback(
                        InfoBarSeverity.Warning,
                        "Server Offline — Saved Encrypted Draft",
                        $"Hive server is unreachable. Ticket saved locally in DPAPI-encrypted draft queue (Draft ID: {saved.ClientDraftId}). Click 'Sync Drafts' when back online.");
                    return;
                }

                SetFeedback(
                    InfoBarSeverity.Error,
                    "Ticket Submission Failed",
                    result.ErrorMessage ?? "Unable to create support ticket.");
                return;
            }

            if (!string.IsNullOrWhiteSpace(request.ClientDraftId))
            {
                _draftStore.DeleteDraft(_currentActor.UserSid, request.ClientDraftId);
                ReloadPendingDrafts(_currentActor.UserSid);
            }

            var created = result.Value;
            ClearCreateForm();
            await LoadAsync();
            SelectedTicket = Tickets.FirstOrDefault(t => t.TicketId == created.TicketId) ?? SelectedTicket;
            SetFeedback(
                InfoBarSeverity.Success,
                "Support Ticket Created",
                $"Created {created.TicketNumber} ({created.TicketType}) in status {created.Status}.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteDraftOrSubmit))]
    private void SaveDraft()
    {
        if (_currentActor is null)
        {
            SetFeedback(InfoBarSeverity.Error, "Authentication Required", "Sign in to save encrypted per-user ticket drafts.");
            return;
        }

        if (!TryBuildTicketRequest(out var request, out var validationError) || request is null)
        {
            SetFeedback(InfoBarSeverity.Warning, "Draft Validation Required", validationError ?? "Complete all required ticket fields.");
            return;
        }

        var saved = _draftStore.SaveDraft(_currentActor.UserSid, request);
        ReloadPendingDrafts(_currentActor.UserSid);
        ClearCreateForm();
        SetFeedback(
            InfoBarSeverity.Success,
            "Offline Draft Saved (DPAPI)",
            $"Saved encrypted draft '{saved.Request.Title}' (ClientDraftId {saved.ClientDraftId}).");
    }

    [RelayCommand(CanExecute = nameof(CanExecuteDraftOrSubmit))]
    private async Task SyncDraftsAsync()
    {
        if (_currentActor is null)
        {
            SetFeedback(InfoBarSeverity.Error, "Authentication Required", "Sign in to sync offline ticket drafts.");
            return;
        }

        IsBusy = true;
        try
        {
            var sync = await _draftStore.SyncPendingDraftsAsync(_currentActor.UserSid, _apiClient);
            ReloadPendingDrafts(_currentActor.UserSid);

            if (sync.SyncedCount > 0)
            {
                await LoadAsync();
            }

            var severity = sync.StoppedDueToOffline || sync.FailedCount > 0
                ? InfoBarSeverity.Warning
                : InfoBarSeverity.Success;
            SetFeedback(severity, "Draft Sync Complete", sync.SummaryMessage);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void LoadDraftIntoForm(SupportDraftItemViewModel draftItem)
    {
        ArgumentNullException.ThrowIfNull(draftItem);
        var req = draftItem.Draft.Request;
        _editingDraftId = draftItem.ClientDraftId;
        NewSiteId = req.SiteId;
        SelectedTicketType = req.TicketType;
        SelectedSeverity = req.Severity;
        NewTitle = req.Title;
        NewDescription = req.Description;
        NewAssetIdText = req.AssetId?.ToString("D") ?? string.Empty;
        NewDeviceIdText = req.DeviceId?.ToString("D") ?? string.Empty;
        NewRequestedAssetCategory = string.IsNullOrWhiteSpace(req.RequestedAssetCategory)
            ? nameof(AssetCategory.ForensicWriteBlocker)
            : req.RequestedAssetCategory;
        NewRequestedQuantity = Math.Max(0, req.RequestedQuantity);
        AttachDiagnosticBundle = req.DiagnosticBundle is not null;
        if (req.DiagnosticBundle is not null)
        {
            _rawDiagnosticCapture = req.DiagnosticBundle;
            RecomputeSanitizedDiagnosticPreview();
        }

        SetFeedback(InfoBarSeverity.Informational, "Draft Loaded", $"Loaded draft '{req.Title}' into the form.");
    }

    public void DeleteDraft(SupportDraftItemViewModel draftItem)
    {
        if (_currentActor is null || draftItem is null)
        {
            return;
        }

        if (_draftStore.DeleteDraft(_currentActor.UserSid, draftItem.ClientDraftId))
        {
            ReloadPendingDrafts(_currentActor.UserSid);
            SetFeedback(InfoBarSeverity.Informational, "Draft Deleted", $"Removed offline draft '{draftItem.Title}'.");
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteComment))]
    private async Task AddCommentAsync()
    {
        if (SelectedTicket is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(NewCommentBody))
        {
            SetFeedback(InfoBarSeverity.Warning, "Comment Required", "Enter a comment message before posting.");
            return;
        }

        var isInternal = CanManageSupportQueue && NewCommentIsInternal;
        var targetTicketId = SelectedTicket.TicketId;

        IsBusy = true;
        try
        {
            var result = await _apiClient.AddSupportTicketCommentAsync(
                targetTicketId,
                new AddTicketCommentRequest(NewCommentBody.Trim(), isInternal));

            if (!result.IsSuccess)
            {
                SetFeedback(
                    InfoBarSeverity.Error,
                    "Failed to Post Comment",
                    result.ErrorMessage ?? "Server rejected ticket comment.");
                return;
            }

            NewCommentBody = string.Empty;
            NewCommentIsInternal = false;
            await ReloadSingleTicketAsync(targetTicketId);
            SetFeedback(InfoBarSeverity.Success, "Comment Posted", isInternal ? "Internal supervisor note added." : "Comment added to ticket.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteQueueAction))]
    private async Task UpdateWorkflowAsync()
    {
        if (!CanManageSupportQueue || SelectedTicket is null)
        {
            return;
        }

        var targetTicket = SelectedTicket;
        IsBusy = true;
        try
        {
            var request = new UpdateTicketWorkflowRequest(
                TargetStatus: SelectedWorkflowTargetStatus,
                AssignedToUserSid: NullIfBlank(WorkflowAssignedToSid),
                Note: NullIfBlank(WorkflowNote),
                ExpectedRowVersion: targetTicket.Dto.RowVersion);

            var result = await _apiClient.UpdateSupportTicketWorkflowAsync(targetTicket.TicketId, request);
            if (!result.IsSuccess || result.Value is null)
            {
                var title = result.ErrorKind == ApiErrorKind.Conflict
                    ? "Concurrency Conflict (409)"
                    : "Workflow Update Failed";
                SetFeedback(InfoBarSeverity.Error, title, result.ErrorMessage ?? "Workflow transition was rejected.");
                return;
            }

            WorkflowNote = string.Empty;
            await ReloadSingleTicketAsync(result.Value.TicketId);
            SetFeedback(
                InfoBarSeverity.Success,
                "Workflow Updated",
                $"Ticket {result.Value.TicketNumber} transitioned to {result.Value.Status} (v{result.Value.RowVersion}).");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteApprovalAction))]
    private Task ApproveTicketAsync() => SubmitApprovalDecisionAsync(approve: true);

    [RelayCommand(CanExecute = nameof(CanExecuteApprovalAction))]
    private Task RejectTicketAsync() => SubmitApprovalDecisionAsync(approve: false);

    private async Task SubmitApprovalDecisionAsync(bool approve)
    {
        if (!CanApproveSelectedTicket || SelectedTicket is null)
        {
            SetFeedback(
                InfoBarSeverity.Error,
                "Approval Not Permitted",
                "Dual-control policy prevents approving your own request or acting outside your site scope.");
            return;
        }

        if (!approve && string.IsNullOrWhiteSpace(ApprovalReason))
        {
            SetFeedback(InfoBarSeverity.Warning, "Reason Required", "Provide a rejection reason before rejecting a request.");
            return;
        }

        var targetTicket = SelectedTicket;
        IsBusy = true;
        try
        {
            var request = new ApproveTicketRequest(
                Approve: approve,
                Reason: NullIfBlank(ApprovalReason),
                ExpectedRowVersion: targetTicket.Dto.RowVersion);

            var result = await _apiClient.ApproveSupportTicketAsync(targetTicket.TicketId, request);
            if (!result.IsSuccess || result.Value is null)
            {
                var title = result.ErrorKind == ApiErrorKind.Conflict
                    ? "Concurrency Conflict (409)"
                    : "Approval Decision Failed";
                SetFeedback(InfoBarSeverity.Error, title, result.ErrorMessage ?? "Server rejected approval decision.");
                return;
            }

            ApprovalReason = string.Empty;
            await ReloadSingleTicketAsync(result.Value.TicketId);
            SetFeedback(
                InfoBarSeverity.Success,
                approve ? "Request Approved" : "Request Rejected",
                $"Ticket {result.Value.TicketNumber} is now {result.Value.Status} ({result.Value.ApprovalState}).");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteQueueAction))]
    private async Task FulfillEquipmentAsync()
    {
        if (!CanManageSupportQueue || SelectedTicket is null)
        {
            return;
        }

        if (!TryParseGuidList(FulfillAssetIdsText, out var assetIds) || assetIds.Count == 0)
        {
            SetFeedback(InfoBarSeverity.Warning, "Asset IDs Required", "Enter one or more comma-separated asset GUIDs to fulfil.");
            return;
        }

        if (!TryParseLongList(FulfillAssetRowVersionsText, out var rowVersions) || rowVersions.Count != assetIds.Count)
        {
            SetFeedback(
                InfoBarSeverity.Warning,
                "Row Versions Required",
                "Enter comma-separated expected asset row versions matching the asset GUID count.");
            return;
        }

        Guid? assignedDeviceId = null;
        if (!string.IsNullOrWhiteSpace(FulfillAssignedDeviceIdText))
        {
            if (!Guid.TryParse(FulfillAssignedDeviceIdText.Trim(), out var parsedDevice))
            {
                SetFeedback(InfoBarSeverity.Warning, "Invalid Device ID", "Assigned Device ID must be a valid GUID.");
                return;
            }
            assignedDeviceId = parsedDevice;
        }

        if (string.IsNullOrWhiteSpace(FulfillReason))
        {
            SetFeedback(InfoBarSeverity.Warning, "Reason Required", "Enter a mandatory custody transfer reason.");
            return;
        }

        var dto = SelectedTicket.Dto;
        if (!SupportTicketStateMachine.TryParseType(dto.TicketType, out var ticketType) ||
            !SupportTicketStateMachine.TryParseStatus(dto.Status, out var ticketStatus) ||
            !SupportTicketStateMachine.TryParseApprovalState(dto.ApprovalState, out var approvalState))
        {
            SetFeedback(InfoBarSeverity.Error, "Invalid Ticket State", "Unable to parse ticket workflow state.");
            return;
        }

        var plan = SupportPolicyEvaluator.EvaluateEquipmentFulfilment(
            ticketType,
            ticketStatus,
            approvalState,
            dto.RequestedQuantity,
            dto.FulfilledQuantity,
            assetIds,
            rowVersions);

        if (!plan.IsValid)
        {
            SetFeedback(InfoBarSeverity.Warning, "Fulfilment Policy Blocked", plan.ValidationError ?? "Invalid fulfilment batch.");
            return;
        }

        IsBusy = true;
        try
        {
            var request = new FulfillEquipmentRequest(
                AssetIds: assetIds,
                ExpectedAssetRowVersions: rowVersions,
                AssignedUserSid: NullIfBlank(FulfillAssignedUserSid),
                AssignedDeviceId: assignedDeviceId,
                NewLocationLabel: NullIfBlank(FulfillLocationLabel),
                Reason: FulfillReason.Trim(),
                ExpectedTicketRowVersion: dto.RowVersion);

            var result = await _apiClient.FulfillEquipmentRequestAsync(dto.TicketId, request);
            if (!result.IsSuccess || result.Value is null)
            {
                var title = result.ErrorKind == ApiErrorKind.Conflict
                    ? "Concurrency Conflict (409)"
                    : "Equipment Fulfilment Failed";
                SetFeedback(InfoBarSeverity.Error, title, result.ErrorMessage ?? "Equipment fulfilment was rejected.");
                return;
            }

            FulfillAssetIdsText = string.Empty;
            FulfillAssetRowVersionsText = string.Empty;
            FulfillReason = string.Empty;
            await ReloadSingleTicketAsync(result.Value.TicketId);
            SetFeedback(
                InfoBarSeverity.Success,
                "Equipment Fulfilled",
                $"Ticket {result.Value.TicketNumber}: fulfilled {result.Value.FulfilledQuantity}/{result.Value.RequestedQuantity} ({result.Value.Status}).");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task UploadAttachmentAsync(string fileName, byte[] payload)
    {
        if (SelectedTicket is null)
        {
            SetFeedback(InfoBarSeverity.Warning, "No Ticket Selected", "Select a ticket before uploading an attachment.");
            return;
        }

        var validation = TicketAttachmentValidator.Validate(fileName, payload);
        if (!validation.IsAllowed)
        {
            SetFeedback(
                InfoBarSeverity.Error,
                "Attachment Blocked",
                validation.RejectionReason ?? "File failed attachment security validation.");
            return;
        }

        var targetTicketId = SelectedTicket.TicketId;
        IsBusy = true;
        try
        {
            var result = await _apiClient.UploadSupportTicketAttachmentAsync(
                targetTicketId,
                validation.SanitizedFileName,
                payload,
                validation.NormalizedContentType);

            if (!result.IsSuccess || result.Value is null)
            {
                SetFeedback(
                    InfoBarSeverity.Error,
                    "Attachment Upload Failed",
                    result.ErrorMessage ?? "Server rejected attachment upload.");
                return;
            }

            await ReloadSingleTicketAsync(targetTicketId);
            SetFeedback(
                InfoBarSeverity.Success,
                "Attachment Uploaded",
                $"Uploaded '{result.Value.FileName}' ({result.Value.QuarantineStatus}).");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ReportUiError(string title, string message) =>
        SetFeedback(InfoBarSeverity.Error, title, message);

    private bool CanExecuteDraftOrSubmit() => !IsBusy && IsSignedIn;
    private bool CanExecuteComment() => !IsBusy && SelectedTicket is not null;
    private bool CanExecuteQueueAction() => !IsBusy && CanManageSupportQueue && SelectedTicket is not null;
    private bool CanExecuteApprovalAction() => !IsBusy && CanApproveSelectedTicket && SelectedTicket is not null;

    private void RecomputeSanitizedDiagnosticPreview()
    {
        if (_rawDiagnosticCapture is null)
        {
            _sanitizedDiagnosticPreview = null;
            DiagnosticPreviewSummaryText = "Click 'Preview Diagnostics' to capture and sanitize local workstation diagnostics before attaching.";
            DiagnosticIncludedFieldsText = "Included: —";
            DiagnosticRemovedFieldsText = "Removed (opt-out): —";
            return;
        }

        var optOut = new List<string>();
        if (!IncludeDeviceId) optOut.Add("DeviceId");
        if (!IncludeHostname) optOut.Add("Hostname");
        if (!IncludeOsVersion) optOut.Add("OsVersion");
        if (!IncludeAgentVersion) optOut.Add("AgentVersion");
        if (!IncludeRedactedUserSid) optOut.Add("RedactedUserSid");
        if (!IncludeNetworkSummary) optOut.Add("NetworkSummary");
        if (!IncludeHealthSummary) optOut.Add("HealthSummary");
        if (!IncludeRecentEventSummary) optOut.Add("RecentEventSummary");

        var sanitized = DiagnosticBundleSanitizer.Sanitize(_rawDiagnosticCapture, optOut);
        _sanitizedDiagnosticPreview = sanitized;

        DiagnosticIncludedFieldsText = sanitized.IncludedFields.Count > 0
            ? $"Included: {string.Join(", ", sanitized.IncludedFields)}"
            : "Included: None";
        DiagnosticRemovedFieldsText = sanitized.RemovedFields.Count > 0
            ? $"Removed (opt-out): {string.Join(", ", sanitized.RemovedFields)}"
            : "Removed (opt-out): None";

        DiagnosticPreviewSummaryText =
            $"Host={sanitized.Hostname ?? "—"} | OS={sanitized.OsVersion ?? "—"} | SID={sanitized.RedactedUserSid ?? "—"} | " +
            $"Net={sanitized.NetworkSummary ?? "—"} | Health={sanitized.HealthSummary ?? "—"}";
    }

    private bool TryBuildTicketRequest(out CreateSupportTicketRequest? request, out string? error)
    {
        request = null;
        error = null;

        if (string.IsNullOrWhiteSpace(NewSiteId) ||
            string.IsNullOrWhiteSpace(NewTitle) ||
            string.IsNullOrWhiteSpace(NewDescription))
        {
            error = "Site ID, Title, and Description are required.";
            return false;
        }

        Guid? assetId = null;
        if (!string.IsNullOrWhiteSpace(NewAssetIdText))
        {
            if (!Guid.TryParse(NewAssetIdText.Trim(), out var parsedAsset))
            {
                error = "Asset ID must be a valid GUID.";
                return false;
            }
            assetId = parsedAsset;
        }

        Guid? deviceId = null;
        if (!string.IsNullOrWhiteSpace(NewDeviceIdText))
        {
            if (!Guid.TryParse(NewDeviceIdText.Trim(), out var parsedDevice))
            {
                error = "Device ID must be a valid GUID.";
                return false;
            }
            deviceId = parsedDevice;
        }

        var isEquipmentRequest = string.Equals(
            SelectedTicketType,
            nameof(SupportTicketType.EquipmentRequest),
            StringComparison.OrdinalIgnoreCase);

        var requestedQty = isEquipmentRequest ? Math.Max(1, (int)Math.Round(NewRequestedQuantity)) : 0;
        var requestedCategory = isEquipmentRequest ? NullIfBlank(NewRequestedAssetCategory) : null;

        DiagnosticBundlePreviewDto? bundle = null;
        if (AttachDiagnosticBundle)
        {
            if (_rawDiagnosticCapture is null)
            {
                _rawDiagnosticCapture = new DiagnosticBundlePreviewDto(
                    BundleId: Guid.NewGuid().ToString("N"),
                    DeviceId: deviceId,
                    Hostname: Environment.MachineName,
                    OsVersion: Environment.OSVersion.VersionString,
                    AgentVersion: "Console-Only",
                    CapturedAtUtc: DateTimeOffset.UtcNow,
                    RedactedUserSid: _currentActor?.UserSid,
                    NetworkSummary: null,
                    HealthSummary: null,
                    RecentEventSummary: null,
                    IncludedFields: new[] { "DeviceId", "Hostname", "OsVersion", "AgentVersion", "RedactedUserSid" },
                    RemovedFields: Array.Empty<string>());
                RecomputeSanitizedDiagnosticPreview();
            }

            bundle = _sanitizedDiagnosticPreview;
        }

        request = new CreateSupportTicketRequest(
            SiteId: NewSiteId.Trim(),
            TicketType: SelectedTicketType,
            Severity: SelectedSeverity,
            Title: NewTitle.Trim(),
            Description: NewDescription.Trim(),
            AssetId: assetId,
            DeviceId: deviceId,
            RequestedAssetCategory: requestedCategory,
            RequestedQuantity: requestedQty,
            DiagnosticBundle: bundle,
            ClientDraftId: _editingDraftId ?? Guid.NewGuid().ToString("N"));

        return true;
    }

    private void ClearCreateForm()
    {
        _editingDraftId = null;
        NewTitle = string.Empty;
        NewDescription = string.Empty;
        NewAssetIdText = string.Empty;
        NewDeviceIdText = string.Empty;
        NewRequestedQuantity = 1;
    }

    private async Task ReloadSingleTicketAsync(Guid ticketId)
    {
        var single = await _apiClient.GetSupportTicketAsync(ticketId);
        if (single.IsSuccess && single.Value is not null)
        {
            var index = _allTickets.FindIndex(t => t.TicketId == ticketId);
            if (index >= 0)
            {
                _allTickets[index] = single.Value;
            }
            else
            {
                _allTickets.Insert(0, single.Value);
            }

            ApplyTicketFilter(preferredSelectionId: ticketId);
            return;
        }

        await LoadAsync();
    }

    private void PopulatePickers(
        IReadOnlyList<DeviceSummaryDto>? devices,
        IReadOnlyList<AssetSummaryDto>? assets,
        IReadOnlyList<UserAccountDto>? users)
    {
        DevicePickerChoices.Clear();
        if (devices is not null)
        {
            foreach (var d in devices.OrderBy(x => x.Hostname, StringComparer.OrdinalIgnoreCase))
            {
                DevicePickerChoices.Add(new SupportPickerChoice($"{d.Hostname} ({d.SiteId})", d.DeviceId.ToString("D")));
            }
        }

        AssetPickerChoices.Clear();
        if (assets is not null)
        {
            foreach (var a in assets.OrderBy(x => x.AssetNumber, StringComparer.OrdinalIgnoreCase))
            {
                AssetPickerChoices.Add(new SupportPickerChoice($"{a.AssetNumber} · {a.Category} ({a.SiteId})", a.AssetId.ToString("D")));
            }
        }

        UserPickerChoices.Clear();
        if (users is not null)
        {
            foreach (var u in users.Where(u => u.IsActive).OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                UserPickerChoices.Add(new SupportPickerChoice($"{u.DisplayName} ({u.Username})", u.UserId.ToString("D")));
            }
        }
    }

    private void ApplyTicketFilter(Guid? preferredSelectionId = null)
    {
        var previousId = preferredSelectionId ?? SelectedTicket?.TicketId;
        Tickets.Clear();

        var query = _allTickets.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(FilterStatus) &&
            !string.Equals(FilterStatus, "All", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(t => string.Equals(t.Status, FilterStatus, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(FilterSeverity) &&
            !string.Equals(FilterSeverity, "All", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(t => string.Equals(t.Severity, FilterSeverity, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(FilterSiteId))
        {
            var site = FilterSiteId.Trim();
            query = query.Where(t => t.SiteId.Contains(site, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var term = SearchQuery.Trim();
            query = query.Where(t =>
                t.TicketNumber.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                t.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                t.Description.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        SupportTicketItemViewModel? restored = null;
        foreach (var dto in query)
        {
            var item = new SupportTicketItemViewModel(dto);
            Tickets.Add(item);
            if (previousId == dto.TicketId)
            {
                restored = item;
            }
        }

        EmptyTicketsVisibility = Tickets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedTicket = restored ?? Tickets.FirstOrDefault();
    }

    private void UpdateSelectedTicketView(SupportTicketItemViewModel? ticketItem)
    {
        SelectedTicketComments.Clear();
        SelectedTicketAttachments.Clear();
        SelectedTicketEvents.Clear();

        if (ticketItem is null)
        {
            SelectedTicketVisibility = Visibility.Collapsed;
            NoSelectedTicketVisibility = Visibility.Visible;
            ApproveSectionVisibility = Visibility.Collapsed;
            CanApproveSelectedTicket = false;
            SelfApprovalBlockedVisibility = Visibility.Collapsed;
            FulfillSectionVisibility = Visibility.Collapsed;
            SelectedTicketHeaderText = "No ticket selected";
            SelectedTicketMetaText = "Select a support ticket from the queue to view details, comments, attachments, and workflow history.";
            SelectedTicketDescriptionText = string.Empty;
            SelectedTicketDiagnosticsText = string.Empty;
            SelectedTicketDiagnosticsVisibility = Visibility.Collapsed;
            return;
        }

        var dto = ticketItem.Dto;
        SelectedTicketVisibility = Visibility.Visible;
        NoSelectedTicketVisibility = Visibility.Collapsed;

        SelectedTicketHeaderText = $"{dto.TicketNumber} — {dto.Title}";
        SelectedTicketMetaText =
            $"Status: {dto.Status} · Approval: {dto.ApprovalState} · Type: {dto.TicketType} · Severity: {dto.Severity} · " +
            $"Site: {dto.SiteId} · Reporter: {dto.ReporterDisplayName} · Assigned: {dto.AssignedToUserSid ?? "Unassigned"} · v{dto.RowVersion}";
        SelectedTicketDescriptionText = dto.Description;

        if (dto.DiagnosticBundle is { } diag)
        {
            SelectedTicketDiagnosticsVisibility = Visibility.Visible;
            SelectedTicketDiagnosticsText =
                $"Bundle {diag.BundleId} ({diag.CapturedAtUtc.ToLocalTime():g}) · Host: {diag.Hostname ?? "—"} · " +
                $"OS: {diag.OsVersion ?? "—"} · SID: {diag.RedactedUserSid ?? "—"} · " +
                $"Net: {diag.NetworkSummary ?? "—"} · Health: {diag.HealthSummary ?? "—"}";
        }
        else
        {
            SelectedTicketDiagnosticsVisibility = Visibility.Collapsed;
            SelectedTicketDiagnosticsText = string.Empty;
        }

        foreach (var c in dto.Comments.OrderBy(c => c.CreatedAtUtc))
        {
            SelectedTicketComments.Add(new SupportCommentItemViewModel(c));
        }

        foreach (var a in dto.Attachments.OrderByDescending(a => a.UploadedAtUtc))
        {
            SelectedTicketAttachments.Add(new SupportAttachmentItemViewModel(a));
        }

        foreach (var e in dto.Events.OrderByDescending(e => e.CreatedAtUtc))
        {
            SelectedTicketEvents.Add(new SupportEventItemViewModel(e));
        }

        var requiresApproval = SupportTicketStateMachine.TryParseType(dto.TicketType, out var parsedType) &&
                               SupportTicketStateMachine.RequiresApproval(parsedType);
        var isPendingApproval = string.Equals(dto.ApprovalState, nameof(TicketApprovalState.Pending), StringComparison.OrdinalIgnoreCase);
        var isQueueManagerForSite = _currentActor is not null &&
                                    ScopeAuthorizationService.CanManageSupportQueue(_currentActor, dto.SiteId);

        if (requiresApproval && isPendingApproval && isQueueManagerForSite)
        {
            ApproveSectionVisibility = Visibility.Visible;
            CanApproveSelectedTicket = ScopeAuthorizationService.CanApproveSupportRequest(
                _currentActor!,
                dto.SiteId,
                dto.ReporterUserSid);
            SelfApprovalBlockedVisibility = CanApproveSelectedTicket ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            ApproveSectionVisibility = Visibility.Collapsed;
            CanApproveSelectedTicket = false;
            SelfApprovalBlockedVisibility = Visibility.Collapsed;
        }

        var canFulfill = isQueueManagerForSite &&
                         parsedType == SupportTicketType.EquipmentRequest &&
                         string.Equals(dto.ApprovalState, nameof(TicketApprovalState.Approved), StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(dto.Status, nameof(SupportTicketStatus.Fulfilled), StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(dto.Status, nameof(SupportTicketStatus.Closed), StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(dto.Status, nameof(SupportTicketStatus.Rejected), StringComparison.OrdinalIgnoreCase);

        FulfillSectionVisibility = canFulfill ? Visibility.Visible : Visibility.Collapsed;
        if (string.IsNullOrWhiteSpace(FulfillAssignedUserSid))
        {
            FulfillAssignedUserSid = dto.ReporterUserSid;
        }
    }

    private void ReloadPendingDrafts(string userSid)
    {
        PendingDrafts.Clear();
        foreach (var draft in _draftStore.ListDrafts(userSid))
        {
            PendingDrafts.Add(new SupportDraftItemViewModel(draft));
        }

        PendingDraftsVisibility = PendingDrafts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PendingDraftsCountText = $"{PendingDrafts.Count} pending encrypted draft(s)";
    }

    private void UpdateCapabilities(ActorIdentity actor)
    {
        CanManageSupportQueue = !actor.IsDevice &&
                                actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor) &&
                                (actor.AllSitesAccess || actor.AllowedSiteIds.Count > 0);
        ManageQueueVisibility = CanManageSupportQueue ? Visibility.Visible : Visibility.Collapsed;
        CanAddInternalNoteVisibility = CanManageSupportQueue ? Visibility.Visible : Visibility.Collapsed;

        var rolesDisplay = actor.Roles.Count > 0
            ? string.Join(", ", actor.Roles.Select(r => r.ToString()))
            : "None";

        RoleScopeSummaryText = CanManageSupportQueue
            ? $"Support Queue Manager · Roles: {rolesDisplay}"
            : actor.HasRole(HiveRole.Auditor)
                ? $"Auditor Read-Only Scoped View · Roles: {rolesDisplay}"
                : $"My Support Tickets & Requests · Roles: {rolesDisplay}";
    }

    private void ApplyUnauthenticatedState()
    {
        _currentActor = null;
        IsSignedIn = false;
        CanManageSupportQueue = false;
        ManageQueueVisibility = Visibility.Collapsed;
        CanAddInternalNoteVisibility = Visibility.Collapsed;
        RoleScopeSummaryText = "Not signed in";
        _allTickets.Clear();
        Tickets.Clear();
        PendingDrafts.Clear();
        AssetPickerChoices.Clear();
        DevicePickerChoices.Clear();
        UserPickerChoices.Clear();
        SelectedTicketComments.Clear();
        SelectedTicketAttachments.Clear();
        SelectedTicketEvents.Clear();
        _rawDiagnosticCapture = null;
        _sanitizedDiagnosticPreview = null;
        PendingDraftsVisibility = Visibility.Collapsed;
        EmptyTicketsVisibility = Visibility.Visible;
        SelectedTicket = null;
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
            meResult.ErrorMessage ?? "Sign in to access the Service Desk.");
        return null;
    }

    private void SetFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackSeverity = severity;
        FeedbackTitle = title;
        FeedbackMessage = message;
        IsFeedbackOpen = true;
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryParseGuidList(string raw, out List<Guid> guids)
    {
        guids = [];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var tokens = raw.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            if (!Guid.TryParse(token, out var parsed))
            {
                guids.Clear();
                return false;
            }
            guids.Add(parsed);
        }

        return guids.Count > 0;
    }

    private static bool TryParseLongList(string raw, out List<long> values)
    {
        values = [];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var tokens = raw.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            if (!long.TryParse(token, out var parsed))
            {
                values.Clear();
                return false;
            }
            values.Add(parsed);
        }

        return values.Count > 0;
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
