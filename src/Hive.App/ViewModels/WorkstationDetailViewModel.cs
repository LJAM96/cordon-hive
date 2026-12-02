using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Devices;
using Hive.Domain.Fleet;
using Hive.Domain.Identity;
using Hive.Domain.Telemetry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Hive.App.ViewModels;

public sealed class DeviceSoftwareItemViewModel
{
    public DeviceSoftwareItemViewModel(DeviceProductComplianceDto dto, bool canDeployForceUpdate)
    {
        ProductId = dto.ProductId;
        Name = dto.ProductName;
        Publisher = "Managed Forensic Suite";
        ControlledLabel = "Controlled";
        ObservedVersionText = string.IsNullOrWhiteSpace(dto.ObservedVersionRaw) ? "Not installed" : dto.ObservedVersionRaw;
        ApprovedVersionText = string.IsNullOrWhiteSpace(dto.ApprovedVersionRaw) ? "—" : dto.ApprovedVersionRaw;
        StatusText = dto.ComplianceStatus;
        ReasonText = dto.Reason;
        ValidationRefText = string.IsNullOrWhiteSpace(dto.ValidationReference) ? "—" : dto.ValidationReference;
        FreshnessText = dto.LastInventoryAtUtc is { } ts ? ts.ToLocalTime().ToString("g") : "Never";
        IsControlled = true;
        IsOutdatedOrNoncompliant = !string.Equals(dto.ComplianceStatus, "Compliant", StringComparison.OrdinalIgnoreCase) &&
                                   !string.Equals(dto.ComplianceStatus, "Exempt", StringComparison.OrdinalIgnoreCase);
        ApprovedReleaseId = dto.ApprovedReleaseId;
        CanForceUpdate = canDeployForceUpdate &&
                         string.Equals(dto.ComplianceStatus, "UpdateRequired", StringComparison.OrdinalIgnoreCase) &&
                         dto.ApprovedReleaseId.HasValue;
        ForceUpdateVisibility = CanForceUpdate ? Visibility.Visible : Visibility.Collapsed;
        AccessibilityName = $"{Name}, installed {ObservedVersionText}, approved {ApprovedVersionText}, status {StatusText}";
    }

    public DeviceSoftwareItemViewModel(InstalledSoftwareItemDto dto)
    {
        ProductId = null;
        Name = dto.DisplayName;
        Publisher = string.IsNullOrWhiteSpace(dto.Publisher) ? "Unknown publisher" : dto.Publisher;
        ObservedVersionText = string.IsNullOrWhiteSpace(dto.ObservedVersionRaw) ? "Unknown" : dto.ObservedVersionRaw;
        ApprovedVersionText = "—";
        ControlledLabel = "Uncontrolled";
        StatusText = "Uncontrolled";
        ReasonText = $"Detected via {dto.DetectionSource} ({dto.ConfidenceState})";
        ValidationRefText = "—";
        FreshnessText = dto.ObservedAtUtc.ToLocalTime().ToString("g");
        IsControlled = false;
        IsOutdatedOrNoncompliant = false;
        ApprovedReleaseId = null;
        CanForceUpdate = false;
        ForceUpdateVisibility = Visibility.Collapsed;
        AccessibilityName = $"{Name}, {Publisher}, installed {ObservedVersionText}, uncontrolled application";
    }

    public Guid? ProductId { get; }
    public string Name { get; }
    public string Publisher { get; }
    public string ControlledLabel { get; }
    public string ObservedVersionText { get; }
    public string ApprovedVersionText { get; }
    public string StatusText { get; }
    public string ReasonText { get; }
    public string ValidationRefText { get; }
    public string FreshnessText { get; }
    public bool IsControlled { get; }
    public bool IsOutdatedOrNoncompliant { get; }
    public Guid? ApprovedReleaseId { get; }
    public bool CanForceUpdate { get; }
    public Visibility ForceUpdateVisibility { get; }
    public string AccessibilityName { get; }
}

public sealed class DeviceTicketItemViewModel
{
    public DeviceTicketItemViewModel(SupportTicketDto dto)
    {
        TicketId = dto.TicketId;
        TicketNumber = string.IsNullOrWhiteSpace(dto.TicketNumber) ? dto.TicketId.ToString("D")[..8] : dto.TicketNumber;
        Title = dto.Title;
        Status = dto.Status;
        Severity = dto.Severity;
        TicketType = dto.TicketType;
        ReporterDisplay = string.IsNullOrWhiteSpace(dto.ReporterDisplayName) ? dto.ReporterUserSid : dto.ReporterDisplayName;
        LastActivityLocalText = dto.UpdatedAtUtc.ToLocalTime().ToString("g");
        Description = dto.Description;
        CommentsSummary = dto.Comments.Count == 0
            ? "No comments recorded yet."
            : string.Join(Environment.NewLine, dto.Comments.Select(c => $"[{c.CreatedAtUtc.ToLocalTime():g}] {c.AuthorDisplayName}: {c.Body}"));
        DiagnosticBundleSummary = dto.DiagnosticBundle is { } b
            ? $"Bundle {b.BundleId} (captured {b.CapturedAtUtc.ToLocalTime():g}) · Health: {b.HealthSummary ?? "n/a"} · Included: {string.Join(", ", b.IncludedFields)} · Redacted: {string.Join(", ", b.RemovedFields)}"
            : "No diagnostic bundle attached.";
        AttachmentsSummary = dto.Attachments.Count == 0
            ? "No attachments."
            : string.Join(Environment.NewLine, dto.Attachments.Select(a => $"{a.FileName} ({a.ByteLength} B · {a.QuarantineStatus} · {a.UploadedAtUtc.ToLocalTime():g})"));
        AuditEventsSummary = dto.Events.Count == 0
            ? "No workflow events."
            : string.Join(Environment.NewLine, dto.Events.Select(ev => $"[{ev.CreatedAtUtc.ToLocalTime():g}] {ev.EventType} {(ev.ToStatus is not null ? $"→ {ev.ToStatus}" : string.Empty)} {ev.Detail}".Trim()));
        HeaderText = $"{TicketNumber} · {Title}";
        MetaText = $"{Status} · {Severity} · {TicketType} · Updated {LastActivityLocalText}";
        IsOpen = !string.Equals(dto.Status, "Closed", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(dto.Status, "Resolved", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(dto.Status, "Rejected", StringComparison.OrdinalIgnoreCase);
        AccessibilityName = $"{HeaderText}, {MetaText}";
    }

    public Guid TicketId { get; }
    public string TicketNumber { get; }
    public string Title { get; }
    public string Status { get; }
    public string Severity { get; }
    public string TicketType { get; }
    public string ReporterDisplay { get; }
    public string LastActivityLocalText { get; }
    public string Description { get; }
    public string CommentsSummary { get; }
    public string DiagnosticBundleSummary { get; }
    public string AttachmentsSummary { get; }
    public string AuditEventsSummary { get; }
    public string HeaderText { get; }
    public string MetaText { get; }
    public bool IsOpen { get; }
    public string AccessibilityName { get; }
}

public sealed class DeviceNotificationHistoryItemViewModel
{
    public DeviceNotificationHistoryItemViewModel(AdminNotificationSummaryDto dto)
    {
        NotificationId = dto.NotificationId;
        Title = dto.Title;
        SafeSummary = dto.SafeSummary;
        Type = dto.Type;
        Priority = dto.Priority;
        TargetType = dto.TargetType;
        CreatedLocalText = dto.CreatedAtUtc.ToLocalTime().ToString("g");
        HeaderText = $"{Title} ({Priority} {Type})";
        DeliveryBreakdownText =
            $"Target: {TargetType} · Sent {dto.TotalRecipients} · Delivered {dto.DeliveredCount} · Read {dto.ReadCount} · Ack {dto.AcknowledgedCount} · Complete {dto.CompletedCount} · Unresolved {dto.UnresolvedCount}" +
            (dto.IsCancelled ? " · CANCELLED" : string.Empty);
        AccessibilityName = $"{HeaderText}, {CreatedLocalText}, {DeliveryBreakdownText}";
    }

    public Guid NotificationId { get; }
    public string Title { get; }
    public string SafeSummary { get; }
    public string Type { get; }
    public string Priority { get; }
    public string TargetType { get; }
    public string CreatedLocalText { get; }
    public string HeaderText { get; }
    public string DeliveryBreakdownText { get; }
    public string AccessibilityName { get; }
}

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

public sealed record DeviceAssignmentRecordViewModel(
    string HeaderText,
    string DetailText,
    string AccessibilityName);

public sealed record DeviceOperationItemViewModel(
    string HeaderText,
    string StatusDetailText,
    string LockBadgeText,
    string AccessibilityName);

public sealed record DeviceBenchmarkItemViewModel(
    string HeaderText,
    string SummaryText,
    string AccessibilityName);

public sealed record DeviceDeploymentTargetViewModel(
    string HeaderText,
    string DetailText,
    string AccessibilityName);

public sealed partial class WorkstationDetailViewModel : ObservableObject, IAuthStateResettable
{
    private const string UnknownNotReportedText = "Unknown / Not reported";
    private static readonly string[] NotificationTypeOptions = ["Announcement", "RequiredAction", "SoftwareUpdate", "Maintenance", "Informational"];
    private static readonly string[] NotificationPriorityOptions = ["Normal", "High", "Low", "Critical"];

    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private readonly AppSettings _settings;
    private string _currentSiteId = string.Empty;
    private string? _currentAssetNumber;
    private string? _currentAssignedUserSid;
    private long _currentRowVersion;
    private bool _currentIsProtected;
    private List<DeviceSoftwareItemViewModel> _allSoftwareItems = [];
    private List<MetricSampleDto> _lastRecentSamples = [];
    private bool _lastTelemetryOffline = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecuteRemoteAccessAction))]
    [NotifyPropertyChangedFor(nameof(CanExecuteBreakGlassReveal))]
    [NotifyPropertyChangedFor(nameof(CanExecuteManageEscrow))]
    [NotifyPropertyChangedFor(nameof(CanExecuteRequestWake))]
    [NotifyPropertyChangedFor(nameof(CanEditAssignment))]
    [NotifyCanExecuteChangedFor(nameof(RequestRemoteAssistanceCommand))]
    [NotifyCanExecuteChangedFor(nameof(RequestWakeCommand))]
    [NotifyCanExecuteChangedFor(nameof(SendWorkstationNotificationCommand))]
    public partial Guid SelectedDeviceId { get; set; }

    [ObservableProperty]
    public partial int ActiveTabIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoadingVisibility))]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string ProtectionReasonText { get; set; } = "Status unknown";

    [ObservableProperty]
    public partial string ContextualRemoteActionTooltip { get; set; } = "Check connectivity status";

    [ObservableProperty]
    public partial IReadOnlyList<double?> CpuSparkValues { get; set; } = Array.Empty<double?>();

    [ObservableProperty]
    public partial IReadOnlyList<double?> RamSparkValues { get; set; } = Array.Empty<double?>();

    [ObservableProperty]
    public partial IReadOnlyList<double?> GpuSparkValues { get; set; } = Array.Empty<double?>();

    [ObservableProperty]
    public partial IReadOnlyList<double?> DiskSparkValues { get; set; } = Array.Empty<double?>();

    [ObservableProperty]
    public partial int SelectedChartRangeIndex { get; set; } = 1;

    [ObservableProperty]
    public partial string BenchmarksStatusMessage { get; set; } = "No benchmark runs loaded.";

    [ObservableProperty]
    public partial Visibility EmptyDeviceOperationsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyAssignmentHistoryVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyBenchmarksVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyActiveDeploymentsVisibility { get; set; } = Visibility.Visible;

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
    public partial string AssignedUserDisplay { get; set; } = "Unassigned";

    [ObservableProperty]
    public partial string ActiveSessionSummaryText { get; set; } = "No active interactive session";

    [ObservableProperty]
    public partial string AgentVersionDisplay { get; set; } = "—";

    [ObservableProperty]
    public partial string EnrollmentStateDisplay { get; set; } = "—";

    [ObservableProperty]
    public partial ConnectivityState Connectivity { get; set; } = ConnectivityState.Offline;

    [ObservableProperty]
    public partial string ConnectivityText { get; set; } = "Offline";

    [ObservableProperty]
    public partial string ConnectivityGlyph { get; set; } = "\uE711";

    [ObservableProperty]
    public partial string ConnectivityAccessibilityName { get; set; } = "Connectivity: Offline";

    [ObservableProperty]
    public partial string ProtectionBadgeText { get; set; } = "Unknown";

    [ObservableProperty]
    public partial string ProtectionBadgeGlyph { get; set; } = "\uE9CE";

    [ObservableProperty]
    public partial string ContextualRemoteActionLabel { get; set; } = "Recheck Status";

    [ObservableProperty]
    public partial string ContextualRemoteActionGlyph { get; set; } = "\uE72C";

    [ObservableProperty]
    public partial bool IsContextualRemoteActionEnabled { get; set; }

    [ObservableProperty]
    public partial string LastSeenLocalText { get; set; } = "Never";

    [ObservableProperty]
    public partial string CpuMetricText { get; set; } = TelemetryPresentation.UnavailableOfflineText;

    [ObservableProperty]
    public partial double CpuBarValue { get; set; }

    [ObservableProperty]
    public partial Visibility CpuBarVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial string MemoryMetricText { get; set; } = TelemetryPresentation.UnavailableOfflineText;

    [ObservableProperty]
    public partial double MemoryBarValue { get; set; }

    [ObservableProperty]
    public partial Visibility MemoryBarVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial string GpuMetricText { get; set; } = TelemetryPresentation.UnavailableOfflineText;

    [ObservableProperty]
    public partial double GpuBarValue { get; set; }

    [ObservableProperty]
    public partial Visibility GpuBarVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial string DiskMetricText { get; set; } = TelemetryPresentation.UnavailableOfflineText;

    [ObservableProperty]
    public partial double DiskBarValue { get; set; }

    [ObservableProperty]
    public partial Visibility DiskBarVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial PointCollection CpuChartPoints { get; set; } = [];

    [ObservableProperty]
    public partial PointCollection RamChartPoints { get; set; } = [];

    [ObservableProperty]
    public partial Visibility HasChartDataVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial string ChartRangeSummaryText { get; set; } = "No recent live telemetry samples for trend chart.";

    [ObservableProperty]
    public partial string TelemetrySampledLocalText { get; set; } = "No sample recorded";

    [ObservableProperty]
    public partial string ProcessSnapshotHeaderText { get; set; } = "Running Processes";

    [ObservableProperty]
    public partial string ProcessSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int SelectedProcessSortIndex { get; set; }

    [ObservableProperty]
    public partial Visibility EmptyFilteredProcessesVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial string SoftwareSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int SelectedSoftwareFilterIndex { get; set; }

    [ObservableProperty]
    public partial string SoftwareStatusMessage { get; set; } = "No software inventory loaded.";

    [ObservableProperty]
    public partial Visibility EmptySoftwareVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial bool IsSoftwareFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity SoftwareFeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string SoftwareFeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SoftwareFeedbackMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SupportTabHeaderText { get; set; } = "Support tickets";

    [ObservableProperty]
    public partial string DeviceTicketsStatusMessage { get; set; } = "No device-linked tickets loaded.";

    [ObservableProperty]
    public partial DeviceTicketItemViewModel? SelectedDeviceTicket { get; set; }

    [ObservableProperty]
    public partial Visibility EmptyDeviceTicketsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility HasSelectedDeviceTicketVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotifyAudiencePreviewText))]
    [NotifyPropertyChangedFor(nameof(CanSendNotificationNow))]
    [NotifyCanExecuteChangedFor(nameof(SendWorkstationNotificationCommand))]
    public partial int NotifyTargetModeIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotifyAudiencePreviewText))]
    public partial int NotifyTypeIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotifyAudiencePreviewText))]
    public partial int NotifyPriorityIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotifyAudiencePreviewText))]
    [NotifyPropertyChangedFor(nameof(CanSendNotificationNow))]
    [NotifyCanExecuteChangedFor(nameof(SendWorkstationNotificationCommand))]
    public partial string NotifyTitle { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotifyAudiencePreviewText))]
    [NotifyPropertyChangedFor(nameof(CanSendNotificationNow))]
    [NotifyCanExecuteChangedFor(nameof(SendWorkstationNotificationCommand))]
    public partial string NotifyMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsNotifyFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity NotifyFeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string NotifyFeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NotifyFeedbackMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Visibility EmptyDeviceNotificationsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial bool CanPublishNotifications { get; set; }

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
    public Visibility BreakGlassTabVisibility =>
        CanRequestRdp || CanAccessBreakGlass || CanManageEscrow ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CanDeleteEscrowVisibility =>
        CanManageEscrow && HasEscrowedCredential && !IsRemoteAccessBusy ? Visibility.Visible : Visibility.Collapsed;
    // Skeleton only until the first load completes; later refreshes keep the current content on screen
    // instead of inserting the skeleton above it (which shifted the layout and read as flashing).
    private bool _hasCompletedInitialLoad;
    private bool IsInitialLoad => IsLoading && !_hasCompletedInitialLoad;
    public Visibility LoadingVisibility => IsInitialLoad ? Visibility.Visible : Visibility.Collapsed;

    partial void OnIsLoadingChanged(bool value)
    {
        if (!value)
        {
            _hasCompletedInitialLoad = true;
        }
    }
    public bool ReduceMotion => AppThemeService.IsReducedMotionEffective(_settings);
    public Visibility NotificationsComposerVisibility => CanPublishNotifications ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NotificationsReadOnlyNoteVisibility => !CanPublishNotifications ? Visibility.Visible : Visibility.Collapsed;
    public bool CanSendNotificationNow => CanSendWorkstationNotification();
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

    public bool CanEditAssignment =>
        SelectedDeviceId != Guid.Empty && _mainViewModel.HasSupervisorScope;

    public Visibility UnassignedNotifyWarningVisibility =>
        NotifyTargetModeIndex == 0 && string.IsNullOrWhiteSpace(_currentAssignedUserSid)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public string NotifyAudiencePreviewText
    {
        get
        {
            var typeLabel = NotificationTypeOptions[Math.Clamp(NotifyTypeIndex, 0, NotificationTypeOptions.Length - 1)];
            var prioLabel = NotificationPriorityOptions[Math.Clamp(NotifyPriorityIndex, 0, NotificationPriorityOptions.Length - 1)];
            var targetDesc = NotifyTargetModeIndex == 0
                ? string.IsNullOrWhiteSpace(_currentAssignedUserSid)
                    ? "BLOCKED — no user assigned to this workstation"
                    : $"Assigned user: {AssignedUserDisplay} ({_currentAssignedUserSid})"
                : $"Workstation device target: {Hostname}";
            var previewTitle = string.IsNullOrWhiteSpace(NotifyTitle) ? "(untitled)" : NotifyTitle.Trim();
            return $"Preview [{prioLabel} {typeLabel}] → {targetDesc}: \"{previewTitle}\"";
        }
    }

    public string CurrentAssetNumberRaw => _currentAssetNumber ?? string.Empty;
    public string CurrentAssignedUserSidRaw => _currentAssignedUserSid ?? string.Empty;

    public ObservableCollection<SessionItemViewModel> ActiveSessions { get; } = [];
    public ObservableCollection<VolumeItemViewModel> Volumes { get; } = [];
    public ObservableCollection<ProcessItemViewModel> Processes { get; } = [];
    public ObservableCollection<ProcessItemViewModel> FilteredProcesses { get; } = [];
    public ObservableCollection<DeviceSoftwareItemViewModel> FilteredSoftwareItems { get; } = [];
    public ObservableCollection<DeviceTicketItemViewModel> DeviceTickets { get; } = [];
    public ObservableCollection<DeviceNotificationHistoryItemViewModel> DeviceNotifications { get; } = [];
    public ObservableCollection<TelemetryTrendBucketItemViewModel> TelemetryTrendBuckets { get; } = [];
    public ObservableCollection<AuditEventItemViewModel> RecentAuditEvents { get; } = [];
    public ObservableCollection<HardwareChangeItemViewModel> HardwareChanges { get; } = [];
    public ObservableCollection<HealthEventItemViewModel> HealthEvents { get; } = [];
    public ObservableCollection<WakeRequestItemViewModel> WakeRequests { get; } = [];
    public ObservableCollection<DeviceOperationItemViewModel> DeviceActiveOperations { get; } = [];
    public ObservableCollection<DeviceAssignmentRecordViewModel> AssignmentHistory { get; } = [];
    public ObservableCollection<DeviceBenchmarkItemViewModel> DeviceBenchmarkRuns { get; } = [];
    public ObservableCollection<DeviceDeploymentTargetViewModel> DeviceActiveDeployments { get; } = [];

    public WorkstationDetailViewModel(HiveApiClient apiClient, MainViewModel mainViewModel, AppSettings settings)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
        _settings = settings;
    }

    public void ClearSensitiveState()
    {
        SelectedDeviceId = Guid.Empty;
        ClearDetails();
    }

    partial void OnSelectedChartRangeIndexChanged(int value) => RebuildChartSeries();

    partial void OnProcessSearchQueryChanged(string value) => ApplyProcessFilterAndSort();
    partial void OnSelectedProcessSortIndexChanged(int value) => ApplyProcessFilterAndSort();
    partial void OnSoftwareSearchQueryChanged(string value) => ApplySoftwareFilter();
    partial void OnSelectedSoftwareFilterIndexChanged(int value) => ApplySoftwareFilter();
    partial void OnSelectedDeviceTicketChanged(DeviceTicketItemViewModel? value) =>
        HasSelectedDeviceTicketVisibility = value is null ? Visibility.Collapsed : Visibility.Visible;
    partial void OnNotifyTargetModeIndexChanged(int value) => OnPropertyChanged(nameof(UnassignedNotifyWarningVisibility));

    [RelayCommand]
    public Task RefreshAsync() => SelectedDeviceId != Guid.Empty
        ? LoadAsync(SelectedDeviceId)
        : Task.CompletedTask;

    public async Task LoadAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        var isSameDevice = SelectedDeviceId == deviceId;
        if (!isSameDevice)
        {
            ActiveTabIndex = 0;
        }

        SelectedDeviceId = deviceId;
        IsRemoteAccessFeedbackOpen = false;
        IsWakeFeedbackOpen = false;
        IsSoftwareFeedbackOpen = false;
        IsNotifyFeedbackOpen = false;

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
            var complianceTask = _apiClient.GetWorkstationComplianceAsync(deviceId, cancellationToken);
            var activeOpsTask = _apiClient.GetActiveForensicOperationsAsync(deviceId: deviceId, cancellationToken: cancellationToken);
            await Task.WhenAll(
                detailTask,
                telemetryTask,
                escrowTask,
                historyTask,
                hardwareTask,
                osTask,
                healthTask,
                wakeCapabilityTask,
                wakeRequestsTask,
                complianceTask,
                activeOpsTask);

            var detailResult = detailTask.Result;
            var telemetryResult = telemetryTask.Result;
            var escrowResult = escrowTask.Result;
            var historyResult = historyTask.Result;
            var hardwareResult = hardwareTask.Result;
            var osResult = osTask.Result;
            var healthResult = healthTask.Result;
            var wakeCapabilityResult = wakeCapabilityTask.Result;
            var wakeRequestsResult = wakeRequestsTask.Result;
            var complianceResult = complianceTask.Result;
            var activeOpsResult = activeOpsTask.Result;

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
            _currentAssetNumber = detail.AssetNumber;
            _currentAssignedUserSid = detail.AssignedUserSid;
            _currentRowVersion = detail.RowVersion;

            var ticketsTask = _apiClient.GetSupportTicketsAsync(siteId: detail.SiteId, deviceId: deviceId, cancellationToken: cancellationToken);
            var notificationsTask = _apiClient.GetAdminNotificationsAsync(cancellationToken);
            var productsTask = _apiClient.GetSoftwareProductsAsync(cancellationToken);
            var deploymentsTask = _apiClient.GetDeploymentsAsync(siteId: detail.SiteId, cancellationToken: cancellationToken);
            var benchmarksTask = _apiClient.GetBenchmarkRunsAsync(deviceId: deviceId, cancellationToken);
            await Task.WhenAll(ticketsTask, notificationsTask, productsTask, deploymentsTask, benchmarksTask);

            Hostname = detail.Hostname;
            SiteIdDisplay = detail.SiteId;
            AssetNumberDisplay = string.IsNullOrWhiteSpace(detail.AssetNumber) ? "Unassigned" : detail.AssetNumber;
            AssignedUserDisplay = !string.IsNullOrWhiteSpace(detail.AssignedUserDisplayName)
                ? detail.AssignedUserDisplayName!
                : string.IsNullOrWhiteSpace(detail.AssignedUserSid)
                    ? "Unassigned"
                    : detail.AssignedUserSid;
            AgentVersionDisplay = string.IsNullOrWhiteSpace(detail.AgentVersion) ? "Unknown" : detail.AgentVersion;
            EnrollmentStateDisplay = detail.EnrollmentState;

            var lastSeenUtc = telemetry?.LastSeenUtc ?? detail.LastSeenUtc;
            LastSeenLocalText = TelemetryPresentation.FormatLastSeenLocal(lastSeenUtc);

            var connectivity = TelemetryPresentation.ParseConnectivity(
                telemetry?.ConnectivityState ?? detail.ConnectivityState,
                lastSeenUtc);
            Connectivity = connectivity;
            ConnectivityText = TelemetryPresentation.GetConnectivityText(connectivity);
            ConnectivityGlyph = TelemetryPresentation.GetConnectivityGlyph(connectivity);
            ConnectivityAccessibilityName = $"Connectivity: {ConnectivityText}, Last seen {LastSeenLocalText}";

            ActiveSessions.Clear();
            foreach (var session in detail.ActiveSessions)
            {
                ActiveSessions.Add(new SessionItemViewModel(session));
            }
            EmptySessionsVisibility = ActiveSessions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var primarySession = detail.ActiveSessions.FirstOrDefault();
            ActiveSessionSummaryText = primarySession is not null
                ? $"Session {primarySession.SessionId}: {(string.IsNullOrWhiteSpace(primarySession.UserSid) ? "System" : primarySession.UserSid)} ({primarySession.SessionState})"
                : "No interactive session";

            var activeLockOp = activeOpsResult.IsSuccess && activeOpsResult.Value is { Count: > 0 } ops
                ? ops.FirstOrDefault(o => o.ProtectionLockActive)
                : null;
            var hasActiveOpLock = activeLockOp is not null;
            var isOffline = connectivity == ConnectivityState.Offline;
            _currentIsProtected = hasActiveOpLock;
            ProtectionBadgeText = isOffline && !_currentIsProtected
                ? "Unknown"
                : _currentIsProtected
                    ? "Protected"
                    : "Clear";
            ProtectionBadgeGlyph = isOffline && !_currentIsProtected
                ? "\uE9CE"
                : _currentIsProtected
                    ? "\uE72E"
                    : "\uE73E";
            ProtectionReasonText = hasActiveOpLock
                ? $"Active {activeLockOp!.OperationType}: {activeLockOp.ProductName} ({activeLockOp.Confidence})"
                : isOffline
                    ? "Protection state unknown while offline (fails closed)"
                    : "No active forensic workload lock";

            var protectedProcessSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (productsTask.Result.IsSuccess && productsTask.Result.Value is not null)
            {
                foreach (var p in productsTask.Result.Value)
                {
                    foreach (var procName in p.ProtectedProcessNames)
                    {
                        if (!string.IsNullOrWhiteSpace(procName))
                        {
                            protectedProcessSet.Add(procName.Trim());
                        }
                    }
                }
            }

            ApplyTelemetry(telemetry, telemetryResult, isOffline, protectedProcessSet);
            UpdateRolePermissions();
            UpdateContextualRemoteButton();
            ApplyEscrowStatus(escrowResult);
            ApplyHistory(historyResult);
            ApplyHardware(hardwareResult);
            ApplyOs(osResult);
            ApplyHealth(healthResult);
            ApplyWakeCapability(wakeCapabilityResult);
            ApplyWakeRequests(wakeRequestsResult);
            ApplySoftwareCompliance(complianceResult);
            ApplyDeviceTickets(ticketsTask.Result);
            ApplyDeviceNotifications(notificationsTask.Result, deviceId, detail.AssignedUserSid, detail.SiteId);
            ApplyActiveOperations(activeOpsResult);
            ApplyAssignmentHistory(detail.AssignmentHistory);
            ApplyDeviceBenchmarks(benchmarksTask.Result);
            ApplyDeviceDeployments(deploymentsTask.Result, deviceId);

            OnPropertyChanged(nameof(UnassignedNotifyWarningVisibility));
            OnPropertyChanged(nameof(NotifyAudiencePreviewText));
            SendWorkstationNotificationCommand.NotifyCanExecuteChanged();

            StatusMessage = $"Loaded {detail.Hostname} ({ConnectivityText}).";
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<string?> UpdateAssignmentAsync(
        string? assetNumber,
        string? assignedUserSid,
        CancellationToken cancellationToken = default)
    {
        if (SelectedDeviceId == Guid.Empty)
        {
            return "No workstation selected.";
        }

        var result = await _apiClient.UpdateWorkstationAssignmentAsync(
            SelectedDeviceId,
            new UpdateAssignmentRequest(
                string.IsNullOrWhiteSpace(assetNumber) ? null : assetNumber.Trim(),
                string.IsNullOrWhiteSpace(assignedUserSid) ? null : assignedUserSid.Trim(),
                _currentRowVersion),
            cancellationToken);

        if (!result.IsSuccess)
        {
            if (result.ErrorKind == ApiErrorKind.Conflict)
            {
                await LoadAsync(SelectedDeviceId, cancellationToken);
                return $"{result.ErrorMessage ?? "Revision conflict (409)."} Latest revision has been reloaded — review before saving again.";
            }

            return result.ErrorMessage ?? "Failed to update assignment.";
        }

        await LoadAsync(SelectedDeviceId, cancellationToken);
        return null;
    }

    public async Task ForceUpdateSoftwareAsync(
        DeviceSoftwareItemViewModel item,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (SelectedDeviceId == Guid.Empty || item.ApprovedReleaseId is not Guid releaseId || string.IsNullOrWhiteSpace(_currentSiteId))
        {
            return;
        }

        var resp = await _apiClient.CreateDeploymentJobAsync(
            new CreateDeploymentJobRequest(
                _currentSiteId,
                releaseId,
                new[] { SelectedDeviceId },
                "Mandatory",
                Confirmed: true),
            cancellationToken);

        if (!resp.IsSuccess || resp.Value is null)
        {
            SoftwareFeedbackSeverity = InfoBarSeverity.Error;
            SoftwareFeedbackTitle = $"Force Update Rejected — {item.Name}";
            SoftwareFeedbackMessage = resp.ErrorMessage ?? "Server declined mandatory deployment request.";
            IsSoftwareFeedbackOpen = true;
            return;
        }

        var job = resp.Value;
        var target = job.Targets.FirstOrDefault(t => t.DeviceId == SelectedDeviceId);
        var stateNote = target is not null ? target.State : "Queued";
        SoftwareFeedbackSeverity = InfoBarSeverity.Success;
        SoftwareFeedbackTitle = $"Mandatory Update Queued — {item.Name} {item.ApprovedVersionText}";
        SoftwareFeedbackMessage =
            $"Deployment job {job.JobId:D} created (state: {stateNote}; reason: {reason.Trim()}). " +
            "Protected workloads defer cleanly and offline machines execute upon reconnect via signed lease & broker verification.";
        IsSoftwareFeedbackOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanSendWorkstationNotification))]
    private async Task SendWorkstationNotificationAsync()
    {
        if (SelectedDeviceId == Guid.Empty)
        {
            return;
        }

        var isUserTarget = NotifyTargetModeIndex == 0;
        var targetType = isUserTarget ? "User" : "Device";
        var targetKey = isUserTarget ? _currentAssignedUserSid : SelectedDeviceId.ToString("D");
        if (string.IsNullOrWhiteSpace(targetKey))
        {
            NotifyFeedbackSeverity = InfoBarSeverity.Warning;
            NotifyFeedbackTitle = "Cannot Target Unassigned User";
            NotifyFeedbackMessage = "Assign a user to this workstation or select the Workstation Device target instead.";
            IsNotifyFeedbackOpen = true;
            return;
        }

        var req = new CreateNotificationRequest(
            Type: NotificationTypeOptions[Math.Clamp(NotifyTypeIndex, 0, NotificationTypeOptions.Length - 1)],
            Priority: NotificationPriorityOptions[Math.Clamp(NotifyPriorityIndex, 0, NotificationPriorityOptions.Length - 1)],
            Title: NotifyTitle.Trim(),
            SafeSummary: NotifyMessage.Trim(),
            TargetType: targetType,
            TargetKeys: new[] { targetKey });

        var resp = await _apiClient.PublishNotificationAsync(req);
        if (!resp.IsSuccess || resp.Value is null)
        {
            NotifyFeedbackSeverity = InfoBarSeverity.Error;
            NotifyFeedbackTitle = "Notification Send Failed";
            NotifyFeedbackMessage = resp.ErrorMessage ?? "Server rejected notification dispatch.";
            IsNotifyFeedbackOpen = true;
            return;
        }

        NotifyFeedbackSeverity = InfoBarSeverity.Success;
        NotifyFeedbackTitle = "Notification Queued Durably";
        NotifyFeedbackMessage =
            $"Sent '{resp.Value.Title}' ({resp.Value.TargetType}; {resp.Value.TotalRecipients} recipient(s)). Offline recipients receive on reconnect.";
        IsNotifyFeedbackOpen = true;
        NotifyTitle = string.Empty;
        NotifyMessage = string.Empty;

        var refreshNotifs = await _apiClient.GetAdminNotificationsAsync();
        ApplyDeviceNotifications(refreshNotifs, SelectedDeviceId, _currentAssignedUserSid, _currentSiteId);
    }

    private bool CanSendWorkstationNotification()
    {
        if (!CanPublishNotifications || SelectedDeviceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(NotifyTitle) || string.IsNullOrWhiteSpace(NotifyMessage))
        {
            return false;
        }

        return NotifyTargetModeIndex == 1 || !string.IsNullOrWhiteSpace(_currentAssignedUserSid);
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
            CanPublishNotifications = false;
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
        CanPublishNotifications = ScopeAuthorizationService.CanPublishNotifications(actor);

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

        OnPropertyChanged(nameof(BreakGlassTabVisibility));
        OnPropertyChanged(nameof(CanDeleteEscrowVisibility));
        OnPropertyChanged(nameof(NotificationsComposerVisibility));
        OnPropertyChanged(nameof(NotificationsReadOnlyNoteVisibility));
        OnPropertyChanged(nameof(CanSendNotificationNow));
    }

    public async Task DeleteEscrowWithReasonAsync(string reason, CancellationToken cancellationToken = default)
    {
        if (SelectedDeviceId == Guid.Empty)
        {
            return;
        }

        IsRemoteAccessBusy = true;
        try
        {
            var resp = await _apiClient.DeleteEscrowCredentialAsync(SelectedDeviceId, cancellationToken);
            if (!resp.IsSuccess)
            {
                SetRemoteAccessFeedback(
                    InfoBarSeverity.Error,
                    "Remove Escrow Failed",
                    resp.ErrorMessage ?? "Unable to remove escrowed credential.");
                return;
            }

            HasEscrowedCredential = false;
            EscrowedAccountUsername = string.Empty;
            EscrowStatusText = "Not Escrowed";
            OnPropertyChanged(nameof(CanDeleteEscrowVisibility));
            SetRemoteAccessFeedback(
                InfoBarSeverity.Informational,
                "Break-Glass Escrow Removed",
                $"Escrow record deleted (reason: {reason.Trim()}).");
        }
        finally
        {
            IsRemoteAccessBusy = false;
        }
    }

    public Task<IReadOnlyList<UserAccountDto>> LoadUsersForAssignmentPickerAsync(CancellationToken cancellationToken = default) =>
        LoadUsersSafeAsync(cancellationToken);

    private async Task<IReadOnlyList<UserAccountDto>> LoadUsersSafeAsync(CancellationToken cancellationToken)
    {
        var resp = await _apiClient.GetUsersAsync(cancellationToken);
        return resp.IsSuccess && resp.Value is not null ? resp.Value : Array.Empty<UserAccountDto>();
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
        bool isOffline,
        IReadOnlySet<string> protectedProcessSet)
    {
        Volumes.Clear();
        Processes.Clear();

        if (telemetry is null)
        {
            CpuMetricText = isOffline ? TelemetryPresentation.UnavailableOfflineText : TelemetryPresentation.UnsupportedUnknownText;
            MemoryMetricText = isOffline ? TelemetryPresentation.UnavailableOfflineText : TelemetryPresentation.UnsupportedUnknownText;
            GpuMetricText = isOffline ? TelemetryPresentation.UnavailableOfflineText : TelemetryPresentation.UnsupportedUnknownText;
            DiskMetricText = isOffline ? TelemetryPresentation.UnavailableOfflineText : TelemetryPresentation.UnsupportedUnknownText;
            CpuBarValue = 0;
            MemoryBarValue = 0;
            GpuBarValue = 0;
            DiskBarValue = 0;
            CpuBarVisibility = Visibility.Collapsed;
            MemoryBarVisibility = Visibility.Collapsed;
            GpuBarVisibility = Visibility.Collapsed;
            DiskBarVisibility = Visibility.Collapsed;
            _lastRecentSamples = [];
            _lastTelemetryOffline = isOffline;
            RebuildChartSeries();
            TelemetrySampledLocalText = "No telemetry available";
            ProcessSnapshotHeaderText = "Running Processes";
            TelemetryStatusMessage = telemetryResult.ErrorMessage ?? "Telemetry endpoint unavailable.";
            EmptyVolumesVisibility = Visibility.Visible;
            EmptyProcessesVisibility = Visibility.Visible;
            ApplyProcessFilterAndSort();
            return;
        }

        var latest = telemetry.LatestSample;
        CpuMetricText = TelemetryPresentation.FormatPercentMetric(latest?.CpuPercent, isOffline);
        MemoryMetricText = TelemetryPresentation.FormatMemoryMetric(latest, isOffline);
        GpuMetricText = TelemetryPresentation.FormatPercentMetric(latest?.GpuPercent, isOffline);
        DiskMetricText = TelemetryPresentation.FormatPercentMetric(latest?.DiskActivePercent, isOffline);

        var cpuVal = isOffline ? null : TelemetrySanitizer.ClampPercent(latest?.CpuPercent);
        var memVal = isOffline ? null : TelemetrySanitizer.ClampPercent(latest?.MemoryUsedPercent);
        var gpuVal = isOffline ? null : TelemetrySanitizer.ClampPercent(latest?.GpuPercent);
        var diskVal = isOffline ? null : TelemetrySanitizer.ClampPercent(latest?.DiskActivePercent);
        CpuBarValue = cpuVal ?? 0;
        MemoryBarValue = memVal ?? 0;
        GpuBarValue = gpuVal ?? 0;
        DiskBarValue = diskVal ?? 0;
        CpuBarVisibility = cpuVal.HasValue ? Visibility.Visible : Visibility.Collapsed;
        MemoryBarVisibility = memVal.HasValue ? Visibility.Visible : Visibility.Collapsed;
        GpuBarVisibility = gpuVal.HasValue ? Visibility.Visible : Visibility.Collapsed;
        DiskBarVisibility = diskVal.HasValue ? Visibility.Visible : Visibility.Collapsed;

        BuildTelemetryChartPoints(telemetry.RecentSamples, isOffline);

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
                Processes.Add(new ProcessItemViewModel(proc, protectedProcessSet.Contains(proc.ImageName)));
            }
        }
        else
        {
            ProcessSnapshotHeaderText = "Running Processes";
        }

        EmptyVolumesVisibility = Volumes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyProcessesVisibility = Processes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyProcessFilterAndSort();

        TelemetryStatusMessage = isOffline
            ? "Workstation is offline; live CPU/RAM/GPU/Disk metrics are unavailable."
            : latest is not null
                ? $"Showing telemetry ({telemetry.RecentSamples.Count} recent sample(s))."
                : "Connected, awaiting first telemetry sample.";
    }

    private void BuildTelemetryChartPoints(IReadOnlyList<MetricSampleDto> recentSamples, bool isOffline)
    {
        _lastRecentSamples = recentSamples?.ToList() ?? [];
        _lastTelemetryOffline = isOffline;
        RebuildChartSeries();
    }

    private void RebuildChartSeries()
    {
        if (_lastTelemetryOffline || _lastRecentSamples.Count == 0)
        {
            CpuChartPoints = [];
            RamChartPoints = [];
            CpuSparkValues = Array.Empty<double?>();
            RamSparkValues = Array.Empty<double?>();
            GpuSparkValues = Array.Empty<double?>();
            DiskSparkValues = Array.Empty<double?>();
            HasChartDataVisibility = Visibility.Collapsed;
            ChartRangeSummaryText = _lastTelemetryOffline
                ? "Workstation is offline; live chart unavailable (never zero-filled)."
                : "No recent live telemetry samples recorded.";
            return;
        }

        var takeCount = SelectedChartRangeIndex switch
        {
            0 => 15,
            2 => 120,
            _ => 60
        };
        var ordered = _lastRecentSamples
            .OrderBy(s => s.SampledAtUtc)
            .TakeLast(takeCount)
            .ToArray();

        CpuSparkValues = ordered.Select(s => TelemetrySanitizer.ClampPercent(s.CpuPercent)).ToArray();
        RamSparkValues = ordered.Select(s => TelemetrySanitizer.ClampPercent(s.MemoryUsedPercent)).ToArray();
        GpuSparkValues = ordered.Select(s => TelemetrySanitizer.ClampPercent(s.GpuPercent)).ToArray();
        DiskSparkValues = ordered.Select(s => TelemetrySanitizer.ClampPercent(s.DiskActivePercent)).ToArray();

        HasChartDataVisibility = Visibility.Visible;
        var spanMinutes = Math.Max(0, (int)Math.Round((ordered[^1].SampledAtUtc - ordered[0].SampledAtUtc).TotalMinutes));
        ChartRangeSummaryText =
            $"{ordered[0].SampledAtUtc.ToLocalTime():t} to {ordered[^1].SampledAtUtc.ToLocalTime():t} ({ordered.Length} samples · ~{spanMinutes}m window · missing samples shown as gaps)";
    }

    private void UpdateContextualRemoteButton()
    {
        if (Connectivity == ConnectivityState.Online)
        {
            ContextualRemoteActionLabel = _currentIsProtected ? "RDP (Protected)" : "Launch LAN RDP";
            ContextualRemoteActionGlyph = _currentIsProtected ? "\uE72E" : "\uE8AF";
            IsContextualRemoteActionEnabled = CanRequestRdp && !_currentIsProtected && !IsRemoteAccessBusy;
            ContextualRemoteActionTooltip = _currentIsProtected
                ? $"RDP blocked: {ProtectionReasonText}"
                : CanRequestRdp
                    ? "Check server policy and launch LAN RDP"
                    : "RDP requires Administrator, Supervisor, or RemoteAccess permission in this site.";
        }
        else if (Connectivity == ConnectivityState.Offline)
        {
            ContextualRemoteActionLabel = "Send Wake on LAN";
            ContextualRemoteActionGlyph = "\uE7E8";
            IsContextualRemoteActionEnabled = CanRequestWake && !IsWakeBusy;
            ContextualRemoteActionTooltip = CanRequestWake
                ? "Send approved relay Wake on LAN permit (offline ≠ powered off)"
                : "Wake on LAN requires Administrator, Supervisor, or RemoteAccess permission in this site.";
        }
        else
        {
            ContextualRemoteActionLabel = "Recheck Status";
            ContextualRemoteActionGlyph = "\uE72C";
            IsContextualRemoteActionEnabled = !IsLoading;
            ContextualRemoteActionTooltip = "Heartbeat is stale/unknown — recheck before remote actions.";
        }
    }

    private void ApplyProcessFilterAndSort()
    {
        var query = ProcessSearchQuery?.Trim() ?? string.Empty;
        IEnumerable<ProcessItemViewModel> items = Processes;
        if (!string.IsNullOrEmpty(query))
        {
            items = items.Where(p =>
                p.ImageName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.PidDisplay.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        items = SelectedProcessSortIndex switch
        {
            1 => items.OrderByDescending(p => p.CpuPercent ?? -1.0).ThenBy(p => p.ImageName, StringComparer.OrdinalIgnoreCase),
            2 => items.OrderBy(p => p.ImageName, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Pid),
            3 => items.OrderBy(p => p.Pid),
            _ => items.OrderByDescending(p => p.WorkingSetBytes).ThenBy(p => p.Pid)
        };

        FilteredProcesses.Clear();
        foreach (var proc in items)
        {
            FilteredProcesses.Add(proc);
        }

        EmptyFilteredProcessesVisibility = FilteredProcesses.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplySoftwareCompliance(ApiResult<DeviceComplianceSummaryDto> complianceResult)
    {
        _allSoftwareItems.Clear();

        if (!complianceResult.IsSuccess || complianceResult.Value is null)
        {
            SoftwareStatusMessage = complianceResult.ErrorMessage ?? "Software inventory compliance unavailable.";
            ApplySoftwareFilter();
            return;
        }

        var actor = BuildCurrentActor();
        var canForceUpdate = actor is not null && ScopeAuthorizationService.CanManageDeployments(actor, _currentSiteId);
        var summary = complianceResult.Value;

        foreach (var product in summary.Products.OrderBy(p => p.ProductName, StringComparer.OrdinalIgnoreCase))
        {
            _allSoftwareItems.Add(new DeviceSoftwareItemViewModel(product, canForceUpdate));
        }

        foreach (var unmanaged in summary.UnmanagedDiscovered.OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            _allSoftwareItems.Add(new DeviceSoftwareItemViewModel(unmanaged));
        }

        var freshness = summary.LastInventoryAtUtc is { } utc ? $"Inventory received {utc.ToLocalTime():g}" : "No inventory snapshot yet";
        SoftwareStatusMessage =
            $"{summary.CompliantCount} compliant · {summary.UpdateRequiredCount} update required · {summary.UnmanagedDiscovered.Count} uncontrolled · {freshness}";
        ApplySoftwareFilter();
    }

    private void ApplySoftwareFilter()
    {
        var query = SoftwareSearchQuery?.Trim() ?? string.Empty;
        IEnumerable<DeviceSoftwareItemViewModel> items = _allSoftwareItems;

        if (SelectedSoftwareFilterIndex == 1)
        {
            items = items.Where(i => i.IsControlled);
        }
        else if (SelectedSoftwareFilterIndex == 2)
        {
            items = items.Where(i => i.IsControlled && i.IsOutdatedOrNoncompliant);
        }

        if (!string.IsNullOrEmpty(query))
        {
            items = items.Where(i =>
                i.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                i.Publisher.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                i.StatusText.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        FilteredSoftwareItems.Clear();
        foreach (var item in items)
        {
            FilteredSoftwareItems.Add(item);
        }

        EmptySoftwareVisibility = FilteredSoftwareItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyDeviceTickets(ApiResult<IReadOnlyList<SupportTicketDto>> ticketsResult)
    {
        DeviceTickets.Clear();
        SelectedDeviceTicket = null;

        if (!ticketsResult.IsSuccess || ticketsResult.Value is null)
        {
            SupportTabHeaderText = "Support tickets";
            DeviceTicketsStatusMessage = ticketsResult.ErrorMessage ?? "Device-linked support tickets unavailable.";
            EmptyDeviceTicketsVisibility = Visibility.Visible;
            return;
        }

        var ordered = ticketsResult.Value.OrderByDescending(t => t.UpdatedAtUtc).ToArray();
        var openCount = 0;
        foreach (var ticket in ordered)
        {
            var vm = new DeviceTicketItemViewModel(ticket);
            if (vm.IsOpen)
            {
                openCount++;
            }

            DeviceTickets.Add(vm);
        }

        SelectedDeviceTicket = DeviceTickets.FirstOrDefault();
        EmptyDeviceTicketsVisibility = DeviceTickets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SupportTabHeaderText = openCount > 0 ? $"Support tickets ({openCount})" : "Support tickets";
        DeviceTicketsStatusMessage = $"{DeviceTickets.Count} device-linked ticket(s) ({openCount} open).";
    }

    private void ApplyDeviceNotifications(
        ApiResult<IReadOnlyList<AdminNotificationSummaryDto>> notifResult,
        Guid deviceId,
        string? assignedUserSid,
        string siteId)
    {
        DeviceNotifications.Clear();

        if (!notifResult.IsSuccess || notifResult.Value is null)
        {
            EmptyDeviceNotificationsVisibility = Visibility.Visible;
            return;
        }

        // Filter summary list to relevant target types for this workstation (exclude unrelated user-only messages if unassigned).
        foreach (var notif in notifResult.Value
                     .Where(n => string.Equals(n.TargetType, "Device", StringComparison.OrdinalIgnoreCase) ||
                                 (!string.IsNullOrWhiteSpace(assignedUserSid) &&
                                  string.Equals(n.TargetType, "User", StringComparison.OrdinalIgnoreCase)) ||
                                 string.Equals(n.TargetType, "Site", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(n.TargetType, "AllUsers", StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(n => n.CreatedAtUtc)
                     .Take(25))
        {
            DeviceNotifications.Add(new DeviceNotificationHistoryItemViewModel(notif));
        }

        EmptyDeviceNotificationsVisibility = DeviceNotifications.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyActiveOperations(ApiResult<IReadOnlyList<ForensicOperationDto>> opsResult)
    {
        DeviceActiveOperations.Clear();
        if (opsResult.IsSuccess && opsResult.Value is not null)
        {
            foreach (var op in opsResult.Value)
            {
                var prog = op.ProgressPercent is { } p ? $" · {p:0.#}%" : string.Empty;
                var eta = op.EtaSeconds is { } e ? $" · ETA {e}s" : string.Empty;
                var lockText = op.ProtectionLockActive ? "LOCK ACTIVE" : "Unlocked";
                var detail = $"{op.OperationType} · {op.Status} ({op.Confidence}){prog}{eta} · Updated {op.LastUpdatedAtUtc.ToLocalTime():g}";
                DeviceActiveOperations.Add(new DeviceOperationItemViewModel(
                    $"{op.ProductName} {op.ProductVersion}",
                    detail,
                    lockText,
                    $"{op.ProductName}, {detail}, {lockText}"));
            }
        }

        EmptyDeviceOperationsVisibility = DeviceActiveOperations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyAssignmentHistory(IReadOnlyList<DeviceAssignmentHistoryDto> history)
    {
        AssignmentHistory.Clear();
        foreach (var rec in history.OrderByDescending(h => h.ValidFromUtc).Take(20))
        {
            var user = string.IsNullOrWhiteSpace(rec.UserSid) ? "Unassigned" : rec.UserSid;
            var toText = rec.ValidToUtc is { } end ? $" → {end.ToLocalTime():g}" : " (current)";
            var detail = $"By {rec.AssignedBySid} · {rec.ValidFromUtc.ToLocalTime():g}{toText}";
            AssignmentHistory.Add(new DeviceAssignmentRecordViewModel(user, detail, $"Assigned {user}, {detail}"));
        }

        EmptyAssignmentHistoryVisibility = AssignmentHistory.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyDeviceBenchmarks(ApiResult<IReadOnlyList<BenchmarkRunDto>> benchResult)
    {
        DeviceBenchmarkRuns.Clear();
        if (!benchResult.IsSuccess || benchResult.Value is null)
        {
            BenchmarksStatusMessage = benchResult.StatusCode == HttpStatusCode.Forbidden
                ? "Benchmarks (E10) disabled or restricted."
                : benchResult.ErrorMessage ?? "Benchmark runs unavailable.";
            EmptyBenchmarksVisibility = Visibility.Visible;
            return;
        }

        foreach (var run in benchResult.Value.OrderByDescending(b => b.StartedAtUtc).Take(10))
        {
            var header = $"{run.WorkloadKind} v{run.ProfileVersion} · {run.Status}";
            var summary = $"Started {run.StartedAtUtc.ToLocalTime():g} · Samples: {run.Samples.Count} · {run.ReasonCode ?? "Completed"}";
            DeviceBenchmarkRuns.Add(new DeviceBenchmarkItemViewModel(header, summary, $"{header}, {summary}"));
        }

        EmptyBenchmarksVisibility = DeviceBenchmarkRuns.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BenchmarksStatusMessage = DeviceBenchmarkRuns.Count == 0
            ? "No synthetic benchmark runs recorded for this workstation."
            : $"{DeviceBenchmarkRuns.Count} recent benchmark run(s).";
    }

    private void ApplyDeviceDeployments(ApiResult<IReadOnlyList<DeploymentJobDto>> depResult, Guid deviceId)
    {
        DeviceActiveDeployments.Clear();
        if (depResult.IsSuccess && depResult.Value is not null)
        {
            foreach (var job in depResult.Value.OrderByDescending(j => j.CreatedUtc))
            {
                var target = job.Targets.FirstOrDefault(t => t.DeviceId == deviceId);
                if (target is null)
                {
                    continue;
                }

                var deferText = target.DeferredUntilUtc is { } def ? $" (deferred until {def.ToLocalTime():g})" : string.Empty;
                var detail = $"State: {target.State}{deferText} · Attempts: {target.AttemptCount} · {target.LastMessage ?? target.LastReasonCode ?? "Queued"} · {target.UpdatedUtc.ToLocalTime():g}";
                DeviceActiveDeployments.Add(new DeviceDeploymentTargetViewModel(
                    $"{job.ProductName} {job.Version} ({job.Policy})",
                    detail,
                    $"{job.ProductName} {job.Version}, {detail}"));
            }
        }

        EmptyActiveDeploymentsVisibility = DeviceActiveDeployments.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
        _currentAssetNumber = null;
        _currentAssignedUserSid = null;
        _currentRowVersion = 0;
        _currentIsProtected = false;
        Hostname = "—";
        SiteIdDisplay = "—";
        AssetNumberDisplay = "—";
        AssignedUserDisplay = "Unassigned";
        ActiveSessionSummaryText = "No active interactive session";
        AgentVersionDisplay = "—";
        EnrollmentStateDisplay = "—";
        Connectivity = ConnectivityState.Offline;
        ConnectivityText = "Offline";
        ConnectivityGlyph = TelemetryPresentation.GetConnectivityGlyph(ConnectivityState.Offline);
        ConnectivityAccessibilityName = "Connectivity: Offline";
        ProtectionBadgeText = "Unknown";
        ProtectionBadgeGlyph = "\uE9CE";
        ContextualRemoteActionLabel = "Recheck Status";
        ContextualRemoteActionGlyph = "\uE72C";
        IsContextualRemoteActionEnabled = false;
        LastSeenLocalText = "Never";
        CpuMetricText = TelemetryPresentation.UnavailableOfflineText;
        MemoryMetricText = TelemetryPresentation.UnavailableOfflineText;
        GpuMetricText = TelemetryPresentation.UnavailableOfflineText;
        DiskMetricText = TelemetryPresentation.UnavailableOfflineText;
        CpuBarValue = 0;
        MemoryBarValue = 0;
        GpuBarValue = 0;
        DiskBarValue = 0;
        CpuBarVisibility = Visibility.Collapsed;
        MemoryBarVisibility = Visibility.Collapsed;
        GpuBarVisibility = Visibility.Collapsed;
        DiskBarVisibility = Visibility.Collapsed;
        CpuChartPoints = [];
        RamChartPoints = [];
        HasChartDataVisibility = Visibility.Collapsed;
        ChartRangeSummaryText = "No recent live telemetry samples for trend chart.";
        TelemetrySampledLocalText = "No sample recorded";
        ProcessSnapshotHeaderText = "Running Processes";
        ProcessSearchQuery = string.Empty;
        SelectedProcessSortIndex = 0;
        SoftwareSearchQuery = string.Empty;
        SelectedSoftwareFilterIndex = 0;
        SoftwareStatusMessage = "No software inventory loaded.";
        _allSoftwareItems.Clear();
        FilteredSoftwareItems.Clear();
        EmptySoftwareVisibility = Visibility.Visible;
        SupportTabHeaderText = "Support tickets";
        DeviceTicketsStatusMessage = "No device-linked tickets loaded.";
        DeviceTickets.Clear();
        SelectedDeviceTicket = null;
        EmptyDeviceTicketsVisibility = Visibility.Visible;
        HasSelectedDeviceTicketVisibility = Visibility.Collapsed;
        DeviceNotifications.Clear();
        EmptyDeviceNotificationsVisibility = Visibility.Visible;
        CanPublishNotifications = false;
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
        IsSoftwareFeedbackOpen = false;
        IsNotifyFeedbackOpen = false;
        RemoteAssistanceReason = string.Empty;
        RemoteAssistanceInvitationCommand = string.Empty;
        RemoteAssistanceConsentWarningText = string.Empty;
        RemoteAssistanceExpiryText = string.Empty;
        IsRemoteAccessFeedbackOpen = false;
        ActiveSessions.Clear();
        Volumes.Clear();
        Processes.Clear();
        FilteredProcesses.Clear();
        EmptyFilteredProcessesVisibility = Visibility.Visible;
        TelemetryTrendBuckets.Clear();
        RecentAuditEvents.Clear();
        HardwareChanges.Clear();
        HealthEvents.Clear();
        WakeRequests.Clear();
        DeviceActiveOperations.Clear();
        AssignmentHistory.Clear();
        DeviceBenchmarkRuns.Clear();
        DeviceActiveDeployments.Clear();
        _lastRecentSamples = [];
        _lastTelemetryOffline = true;
        CpuSparkValues = Array.Empty<double?>();
        RamSparkValues = Array.Empty<double?>();
        GpuSparkValues = Array.Empty<double?>();
        DiskSparkValues = Array.Empty<double?>();
        ProtectionReasonText = "Status unknown";
        ContextualRemoteActionTooltip = "Check connectivity status";
        BenchmarksStatusMessage = "No benchmark runs loaded.";
        EmptyDeviceOperationsVisibility = Visibility.Visible;
        EmptyAssignmentHistoryVisibility = Visibility.Visible;
        EmptyBenchmarksVisibility = Visibility.Visible;
        EmptyActiveDeploymentsVisibility = Visibility.Visible;
        OnPropertyChanged(nameof(BreakGlassTabVisibility));
        OnPropertyChanged(nameof(CanDeleteEscrowVisibility));
        OnPropertyChanged(nameof(NotificationsComposerVisibility));
        OnPropertyChanged(nameof(NotificationsReadOnlyNoteVisibility));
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
