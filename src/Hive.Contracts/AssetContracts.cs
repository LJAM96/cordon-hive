namespace Hive.Contracts;

public sealed record CreateAssetRequest(
    string AssetNumber,
    string Category,
    string SiteId,
    string? Manufacturer,
    string? Model,
    string? SerialNumber,
    string SerialProvenance = "Manual",
    string? FirmwareVersion = null,
    string Condition = "Good",
    string? LocationLabel = null,
    Guid? LinkedDeviceId = null,
    DateTimeOffset? AcquiredAtUtc = null,
    DateTimeOffset? WarrantyExpiresAtUtc = null,
    DateTimeOffset? NextVerificationDueUtc = null,
    string? Notes = null);

public sealed record AssetAssignmentDto(
    Guid AssignmentId,
    Guid AssetId,
    string? AssignedUserSid,
    Guid? AssignedDeviceId,
    string? LocationLabel,
    string AssignedBySid,
    string Reason,
    DateTimeOffset ValidFromUtc,
    DateTimeOffset? ValidToUtc);

public sealed record AssetEventDto(
    Guid EventId,
    Guid AssetId,
    string EventType,
    string? PreviousStatus,
    string? NewStatus,
    string? PreviousLocation,
    string? NewLocation,
    string ActorSid,
    string Reason,
    DateTimeOffset OccurredAtUtc);

public sealed record AssetSummaryDto(
    Guid AssetId,
    string AssetNumber,
    string Category,
    string SiteId,
    string Status,
    string Condition,
    string? Manufacturer,
    string? Model,
    string? SerialNumber,
    string SerialProvenance,
    string? LocationLabel,
    Guid? LinkedDeviceId,
    string? AllocatedUserSid,
    bool QrLabelRevoked,
    long RowVersion,
    DateTimeOffset UpdatedAtUtc);

public sealed record AssetDetailDto(
    Guid AssetId,
    string AssetNumber,
    string Category,
    string SiteId,
    string Status,
    string Condition,
    string? Manufacturer,
    string? Model,
    string? SerialNumber,
    string SerialProvenance,
    string? FirmwareVersion,
    string? LocationLabel,
    Guid? LinkedDeviceId,
    string? AllocatedUserSid,
    DateTimeOffset? AcquiredAtUtc,
    DateTimeOffset? WarrantyExpiresAtUtc,
    DateTimeOffset? LastVerifiedAtUtc,
    DateTimeOffset? NextVerificationDueUtc,
    bool QrLabelRevoked,
    long RowVersion,
    string? Notes,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    IReadOnlyList<AssetAssignmentDto> AssignmentHistory,
    IReadOnlyList<AssetEventDto> Events);

public sealed record TransitionAssetStatusRequest(
    string TargetStatus,
    string Reason,
    long ExpectedRowVersion,
    string? UpdatedCondition = null);

public sealed record TransferAssetRequest(
    string? AssignedUserSid,
    Guid? AssignedDeviceId,
    string? NewLocationLabel,
    string Reason,
    long ExpectedRowVersion);

public sealed record VerifyAssetRequest(
    string Condition,
    string Reason,
    long ExpectedRowVersion,
    DateTimeOffset? NextVerificationDueUtc = null,
    string? VerificationReportRef = null);

public sealed record RevokeAssetQrRequest(
    string Reason,
    long ExpectedRowVersion);

public sealed record AssetQrPayloadDto(
    Guid AssetId,
    string AssetNumber,
    string OpaqueUri,
    bool IsRevoked,
    DateTimeOffset GeneratedAtUtc);

public sealed record AssetReconciliationCandidateDto(
    string Outcome,
    string ReasonCode,
    Guid? MatchedAssetId,
    string? ObservedSerial,
    string? ObservedModel,
    bool RequiresManualReview);
