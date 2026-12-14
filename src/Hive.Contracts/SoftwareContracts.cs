namespace Hive.Contracts;

public sealed record InstalledSoftwareItemDto(
    string DisplayName,
    string? Publisher,
    string? ObservedVersionRaw,
    string DetectionSource,
    string InstallScope,
    string ConfidenceState,
    DateTimeOffset ObservedAtUtc);

public sealed record InventorySnapshotRequest(
    long DetectionRevision,
    bool IsComplete,
    IReadOnlyList<InstalledSoftwareItemDto> Items,
    DateTimeOffset CapturedAtUtc);

public sealed record InventorySnapshotResponse(
    int StoredCount,
    DateTimeOffset ServerTimeUtc);

public sealed record SoftwareProductDto(
    Guid ProductId,
    string Name,
    string Publisher,
    string VersionScheme,
    string MatchPattern,
    long DetectionRevision,
    IReadOnlyList<string> ProtectedProcessNames,
    DateTimeOffset CreatedAtUtc);

/// <summary>A tool's update policy: "NotifyOnly" or "ForceUpdate".</summary>
public sealed record SoftwareUpdatePolicyDto(
    Guid ProductId,
    string Policy,
    string? UpdatedBySid,
    DateTimeOffset? UpdatedAtUtc);

public sealed record SetSoftwareUpdatePolicyRequest(string Policy);

/// <summary>The saved policy, plus how many PCs were queued or notified straight away for the current release.</summary>
public sealed record SetSoftwareUpdatePolicyResponse(
    SoftwareUpdatePolicyDto Policy,
    int QueuedDeviceCount,
    int NotifiedDeviceCount);

public sealed record CreateSoftwareProductRequest(
    string Name,
    string Publisher,
    string VersionScheme,
    string MatchPattern,
    IReadOnlyList<string>? ProtectedProcessNames = null);

public sealed record SoftwareReleaseDto(
    Guid ReleaseId,
    Guid ProductId,
    string VersionRaw,
    string VersionScheme,
    string ApprovalState,
    string ValidationReference,
    string? PackageSha256,
    string? ManifestDigest,
    string CreatedBySid,
    string? ApprovedBySid,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ApprovedAtUtc,
    DateTimeOffset? WithdrawnAtUtc,
    string? WithdrawnReason);

public sealed record CreateSoftwareReleaseRequest(
    Guid ProductId,
    string VersionRaw,
    string ValidationReference,
    string? PackageSha256 = null,
    string? ManifestDigest = null);

public sealed record ApproveSoftwareReleaseRequest(
    string? Notes = null);

public sealed record WithdrawSoftwareReleaseRequest(
    string Reason);

public sealed record SoftwareExemptionDto(
    Guid ExemptionId,
    Guid? DeviceId,
    Guid ProductId,
    string? AllowedVersionRaw,
    string Reason,
    string ApprovedBySid,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? RevokedAtUtc,
    string? RevokedBySid,
    string? RevokedReason,
    bool IsActive);

public sealed record CreateSoftwareExemptionRequest(
    Guid? DeviceId,
    Guid ProductId,
    string? AllowedVersionRaw,
    string Reason,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record RevokeSoftwareExemptionRequest(
    string Reason);

public sealed record DeviceProductComplianceDto(
    Guid DeviceId,
    string Hostname,
    string SiteId,
    Guid ProductId,
    string ProductName,
    string? ApprovedVersionRaw,
    string? ObservedVersionRaw,
    string ComplianceStatus,
    string Reason,
    Guid? ActiveExemptionId,
    DateTimeOffset? ExemptionExpiresAtUtc,
    DateTimeOffset? LastInventoryAtUtc,
    Guid? ApprovedReleaseId = null,
    string? ValidationReference = null);

public sealed record DeviceComplianceSummaryDto(
    Guid DeviceId,
    string Hostname,
    string SiteId,
    int CompliantCount,
    int UpdateRequiredCount,
    int AheadUnapprovedCount,
    int NotInstalledCount,
    int ExemptCount,
    int UnknownCount,
    DateTimeOffset? LastInventoryAtUtc,
    IReadOnlyList<DeviceProductComplianceDto> Products,
    IReadOnlyList<InstalledSoftwareItemDto> UnmanagedDiscovered);

/// <summary>
/// One-step "publish an update": the installer (and any side files) were already streamed to the server. An
/// Administrator's update is approved, signed and rolled out immediately; anyone else's waits for an approver.
/// </summary>
public sealed record PublishSoftwareUpdateRequest(
    string Version,
    Guid MainPackageId,
    IReadOnlyList<Guid>? AdditionalPackageIds,
    string InstallerFamily,
    string? SilentArgs,
    IReadOnlyList<string>? ProtectedProcesses,
    string? UpdatePolicy,
    string? Notes,
    PortableInstallRequest? Portable = null);

/// <summary>For InstallerFamily "Portable": the folder (uploaded as one .zip) goes here with a shortcut to LaunchExe.</summary>
public sealed record PortableInstallRequest(string InstallDir, string LaunchExe, string ShortcutName);

public sealed record PublishSoftwareUpdateResponse(
    SoftwareReleaseDto Release,
    bool Released,
    int QueuedDeviceCount,
    int NotifiedDeviceCount,
    string Message);

/// <summary>Return a tool to an earlier version (from the archive) because of a problem with the current one.</summary>
public sealed record RollbackSoftwareRequest(Guid ReleaseId, string Reason);

public sealed record RollbackSoftwareResponse(
    SoftwareReleaseDto Reinstated,
    SoftwareReleaseDto Withdrawn,
    int QueuedDeviceCount,
    string Message);

/// <summary>An approved update for a tool installed on a PC, and how far its install has got.</summary>
public sealed record AvailableSoftwareUpdateDto(
    Guid ProductId,
    string ProductName,
    string? InstalledVersion,
    Guid ReleaseId,
    string Version,
    string Policy,
    string Status,
    string? StatusMessage,
    Guid? TargetId,
    DateTimeOffset? RetryAfterUtc);

public sealed record StartSoftwareUpdateRequest(Guid DeviceId, Guid ReleaseId);

/// <summary>The Hive (app + agent) update feed that enrolled PCs install from.</summary>
public sealed record HiveUpdateFeedDto(
    string? CurrentVersion,
    IReadOnlyList<string> Files,
    bool Writable);

/// <summary>Software Centre: every approved tool and where it stands on one PC.</summary>
public sealed record SoftwareCatalogueDto(
    Guid? DeviceId,
    string? Hostname,
    bool CanManage,
    IReadOnlyList<SoftwareCatalogueItemDto> Items);

/// <summary>
/// One approved tool. <c>State</c>: NotInstalled, UpdateAvailable, UpToDate, Newer (a build newer than the approved one)
/// or Unknown (the PC hasn't reported its software yet). <c>ActiveAction</c> is set while Hive is installing, updating,
/// reinstalling or removing it on this PC.
/// </summary>
public sealed record SoftwareCatalogueItemDto(
    Guid ProductId,
    string Name,
    string Publisher,
    string? Description,
    Guid ReleaseId,
    string ApprovedVersion,
    DateTimeOffset? ReleasedAtUtc,
    string? ReleaseNotes,
    bool Installable,
    string UpdatePolicy,
    string? InstalledVersion,
    string State,
    string? ActiveAction,
    string? ActiveStatus,
    string? ActiveMessage,
    DateTimeOffset? LastActionAtUtc,
    string? LastActionResult);

/// <summary><c>Action</c>: Install, Update, Reinstall or Uninstall.</summary>
public sealed record SoftwareCatalogueActionRequest(Guid DeviceId, Guid ProductId, string Action);

public sealed record SoftwareCatalogueActionResponse(Guid TargetId, string Action, string Message);

/// <summary>Where one tool stands on every lab PC (administrators).</summary>
public sealed record SoftwareProductMachineDto(
    Guid DeviceId,
    string Hostname,
    string? InstalledVersion,
    string State,
    DateTimeOffset? InstalledAtUtc,
    DateTimeOffset? InventoryAtUtc,
    string? ActiveAction,
    string? ActiveStatus);
