namespace Hive.Contracts;

public sealed record AdapterCapabilityDto(
    Guid AdapterId,
    string ProductName,
    string ProductVersion,
    string AdapterSource,
    string SchemaVersion,
    bool SupportsConfirmedStatus,
    bool SupportsProgress,
    bool SupportsEta,
    int PollingBudgetSeconds,
    bool IsApproved,
    DateTimeOffset UpdatedAtUtc);

public sealed record RegisterAdapterCapabilityRequest(
    string ProductName,
    string ProductVersion,
    string AdapterSource,
    string SchemaVersion,
    bool SupportsConfirmedStatus,
    bool SupportsProgress,
    bool SupportsEta,
    int PollingBudgetSeconds,
    bool IsApproved);

public sealed record ForensicOperationEventRequest(
    Guid OperationId,
    string AdapterSource,
    string ProductName,
    string ProductVersion,
    string OperationType,
    string Status,
    string Confidence,
    long Sequence,
    double? ProgressPercent,
    int? EtaSeconds,
    string? EtaMethodology,
    string? PhaseName,
    string? SafeErrorCategory,
    Guid? ProtectionLeaseId,
    DateTimeOffset OccurredAtUtc,
    bool IsCorrectionEvent = false);

public sealed record ForensicOperationDto(
    Guid OperationId,
    Guid DeviceId,
    string SiteId,
    string AdapterSource,
    string ProductName,
    string ProductVersion,
    string OperationType,
    string Status,
    string Confidence,
    long LastSequence,
    double? ProgressPercent,
    int? EtaSeconds,
    string? EtaMethodology,
    string? PhaseName,
    string? SafeErrorCategory,
    Guid? ProtectionLeaseId,
    bool ProtectionLockActive,
    bool IsStale,
    bool IsStalled,
    string StatusNote,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset LastUpdatedAtUtc,
    DateTimeOffset? CompletedAtUtc);

public sealed record ReleaseOperationLockRequest(
    string Reason);
