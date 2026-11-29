namespace Hive.Contracts;

public sealed record SoftwareCentreFeatureStatusDto(
    bool SelfServiceExecutionEnabled,
    bool PeerSharingAllowed);

public sealed record SoftwareCentreReleaseViewDto(
    Guid ReleaseId,
    Guid ProductId,
    string VersionRaw,
    string ApprovalState,
    bool IsActiveApproved,
    bool IsHistorical,
    bool IsHistoricalInstallAllowed,
    bool IsProhibited,
    string? ProhibitedReason,
    bool IsSigned,
    string InstallerType,
    long PackageSizeBytes,
    bool RebootAllowed,
    int? MinOsBuild,
    string ReleaseNotesPlain,
    string ValidationReference,
    IReadOnlyList<Guid> DependencyReleaseIds,
    Guid? RollbackTargetReleaseId,
    string? MigrationNotes,
    bool IsEligibleForSelfService,
    string IneligibilityReasonCode,
    string IneligibilityReason,
    DateTimeOffset? ApprovedAtUtc,
    DateTimeOffset? WithdrawnAtUtc);

public sealed record SoftwareCentreCatalogEntryDto(
    Guid ProductId,
    string Name,
    string Publisher,
    string Category,
    string Description,
    string? InternalSupportRef,
    bool SelfServiceEnabled,
    int? LicenceEntitlementLimit,
    int LicenceEntitlementUsed,
    string VersionScheme,
    IReadOnlyList<string> ProtectedProcessNames,
    IReadOnlyList<SoftwareCentreReleaseViewDto> Releases,
    string? InstalledVersionRaw,
    string? ComplianceStatus);

public sealed record SoftwareCentreCatalogResponse(
    SoftwareCentreFeatureStatusDto FeatureStatus,
    IReadOnlyList<SoftwareCentreCatalogEntryDto> Items,
    DateTimeOffset GeneratedAtUtc);

public sealed record UpsertCatalogMetadataRequest(
    string Category,
    string Description,
    string? InternalSupportRef = null,
    bool SelfServiceEnabled = true,
    int? LicenceEntitlementLimit = null);

public sealed record UpsertReleaseMetadataRequest(
    string? ReleaseNotesPlain,
    bool IsHistoricalInstallAllowed,
    bool IsProhibited,
    string? ProhibitedReason,
    string InstallerType,
    long PackageSizeBytes,
    bool RebootAllowed,
    int? MinOsBuild = null,
    Guid? RollbackTargetReleaseId = null,
    string? MigrationNotes = null);

public sealed record SetReleaseDependenciesRequest(
    IReadOnlyList<Guid> DependsOnReleaseIds);

public sealed record DependencyPlanDto(
    Guid TargetReleaseId,
    IReadOnlyList<Guid> OrderedReleaseIds,
    bool IsValid,
    string ReasonCode,
    string Message);

public sealed record MaintenanceWindowDto(
    Guid WindowId,
    string SiteId,
    string Name,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset EndsAtUtc,
    bool IsActive,
    string CreatedBySid,
    DateTimeOffset CreatedAtUtc);

public sealed record CreateMaintenanceWindowRequest(
    string SiteId,
    string Name,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset EndsAtUtc);

public sealed record SoftwareRolloutRingDto(
    Guid RingId,
    string SiteId,
    Guid ProductId,
    Guid ReleaseId,
    string Stage,
    string Status,
    int MaxConcurrentInstalls,
    int MaxBandwidthKbps,
    double MaxFailurePercent,
    int ActiveCount,
    int SucceededCount,
    int FailedCount,
    string? PauseReason,
    DateTimeOffset UpdatedAtUtc);

public sealed record UpsertSoftwareRolloutRingRequest(
    string SiteId,
    Guid ProductId,
    Guid ReleaseId,
    string Stage,
    int MaxConcurrentInstalls,
    int MaxBandwidthKbps,
    double MaxFailurePercent);

public sealed record RecordRingOutcomeRequest(
    bool Succeeded);

public sealed record RingPromotionResultDto(
    bool Promoted,
    string ReasonCode,
    string Message,
    SoftwareRolloutRingDto? Ring);

public sealed record CreateSoftwareCentreRequest(
    Guid DeviceId,
    Guid ProductId,
    Guid ReleaseId,
    string? IdempotencyKey = null,
    Guid? MaintenanceWindowId = null,
    string? Justification = null,
    bool CreateSupportTicketIfApprovalRequired = false);

public sealed record ApproveSoftwareCentreRequest(
    string? Reason = null,
    Guid? MaintenanceWindowId = null);

public sealed record RejectSoftwareCentreRequest(
    string Reason);

public sealed record DeferSoftwareCentreRequest(
    DateTimeOffset DeferredUntilUtc,
    string Reason);

public sealed record CreateSoftwareRollbackRequest(
    Guid DeviceId,
    Guid ProductId,
    Guid FromReleaseId,
    Guid TargetRollbackReleaseId,
    string MigrationNotes,
    string Reason,
    string? IdempotencyKey = null);

public sealed record SoftwareCentreRequestDto(
    Guid RequestId,
    string SiteId,
    Guid DeviceId,
    Guid ProductId,
    Guid ReleaseId,
    string Kind,
    string State,
    string RequestedBySid,
    string? IdempotencyKey,
    Guid? MaintenanceWindowId,
    DateTimeOffset? DeferredUntilUtc,
    Guid? LinkedDeploymentJobId,
    Guid? LinkedDeploymentTargetId,
    Guid? LinkedSupportTicketId,
    Guid? RollbackFromReleaseId,
    string? MigrationNotes,
    IReadOnlyList<Guid> DependencyReleaseIds,
    string ReasonCode,
    string? Message,
    string? ApprovedBySid,
    DateTimeOffset? ApprovedAtUtc,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record SoftwareCentreHistoryEntryDto(
    Guid EntryId,
    Guid? RequestId,
    Guid DeviceId,
    Guid ProductId,
    Guid ReleaseId,
    string Action,
    string State,
    string ActorSid,
    string ReasonCode,
    string? Message,
    DateTimeOffset OccurredAtUtc);
