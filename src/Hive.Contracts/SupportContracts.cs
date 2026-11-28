namespace Hive.Contracts;

public sealed record DiagnosticBundlePreviewDto(
    string BundleId,
    Guid? DeviceId,
    string? Hostname,
    string? OsVersion,
    string? AgentVersion,
    DateTimeOffset CapturedAtUtc,
    string? RedactedUserSid,
    string? NetworkSummary,
    string? HealthSummary,
    string? RecentEventSummary,
    IReadOnlyList<string> IncludedFields,
    IReadOnlyList<string> RemovedFields);

public sealed record CreateSupportTicketRequest(
    string SiteId,
    string TicketType,
    string Severity,
    string Title,
    string Description,
    Guid? AssetId = null,
    Guid? DeviceId = null,
    string? RequestedAssetCategory = null,
    int RequestedQuantity = 0,
    DiagnosticBundlePreviewDto? DiagnosticBundle = null,
    string? ClientDraftId = null);

public sealed record TicketCommentDto(
    Guid CommentId,
    Guid TicketId,
    string AuthorUserSid,
    string AuthorDisplayName,
    string Body,
    bool IsInternalNote,
    DateTimeOffset CreatedAtUtc);

public sealed record AddTicketCommentRequest(
    string Body,
    bool IsInternalNote = false);

public sealed record TicketEventDto(
    Guid EventId,
    Guid TicketId,
    string ActorUserSid,
    string EventType,
    string? FromStatus,
    string? ToStatus,
    string? Detail,
    DateTimeOffset CreatedAtUtc);

public sealed record TicketAttachmentDto(
    Guid AttachmentId,
    Guid TicketId,
    string FileName,
    string ContentType,
    long ByteLength,
    string Sha256Hex,
    string QuarantineStatus,
    string? ScannerEngine,
    DateTimeOffset UploadedAtUtc);

public sealed record SupportTicketDto(
    Guid TicketId,
    string TicketNumber,
    string SiteId,
    string TicketType,
    string Severity,
    string Status,
    string ApprovalState,
    string Title,
    string Description,
    string ReporterUserSid,
    string ReporterDisplayName,
    string? AssignedToUserSid,
    string? ApprovedByUserSid,
    DateTimeOffset? ApprovedAtUtc,
    Guid? AssetId,
    Guid? DeviceId,
    string? RequestedAssetCategory,
    int RequestedQuantity,
    int FulfilledQuantity,
    DiagnosticBundlePreviewDto? DiagnosticBundle,
    string? ResolutionSummary,
    string? ClientDraftId,
    long RowVersion,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? ResolvedAtUtc,
    IReadOnlyList<TicketCommentDto> Comments,
    IReadOnlyList<TicketEventDto> Events,
    IReadOnlyList<TicketAttachmentDto> Attachments);

public sealed record UpdateTicketWorkflowRequest(
    string TargetStatus,
    string? AssignedToUserSid = null,
    string? Note = null,
    long ExpectedRowVersion = 0);

public sealed record ApproveTicketRequest(
    bool Approve,
    string? Reason = null,
    long ExpectedRowVersion = 0);

public sealed record FulfillEquipmentRequest(
    IReadOnlyList<Guid> AssetIds,
    IReadOnlyList<long> ExpectedAssetRowVersions,
    string? AssignedUserSid,
    Guid? AssignedDeviceId,
    string? NewLocationLabel,
    string Reason,
    long ExpectedTicketRowVersion);
