namespace Hive.Contracts;

public sealed record PackageUploadResponse(
    Guid Id,
    string FileName,
    string Sha256,
    long SizeBytes,
    string ContentType,
    DateTimeOffset UploadedUtc);

public sealed record SignedReleaseManifestDto(
    Guid ReleaseId,
    Guid ProductId,
    string ProductName,
    string Version,
    string InstallerType,
    string PackageSha256,
    long PackageSizeBytes,
    string DownloadRelativeUrl,
    string SilentArgs,
    string VerificationType,
    string VerificationTarget,
    string ExpectedVersion,
    IReadOnlyList<string> ProtectedProcesses,
    bool RebootAllowed,
    string InstallProfile,
    DateTimeOffset IssuedUtc,
    DateTimeOffset ExpiresUtc,
    string KeyId,
    string? PackageFileName = null,
    IReadOnlyList<SignedManifestFileDto>? AdditionalFiles = null,
    SignedPortableInstallDto? Portable = null);

public sealed record SignedPortableInstallDto(string InstallDir, string LaunchExe, string ShortcutName);

public sealed record SignedManifestFileDto(
    string FileName,
    string PackageSha256,
    long PackageSizeBytes,
    string DownloadRelativeUrl);

public sealed record SignedManifestEnvelopeDto(
    SignedReleaseManifestDto Manifest,
    string ManifestCanonicalJson,
    string SignatureBase64,
    string Algorithm,
    string PublicKeyPem);

public sealed record SignReleaseRequest(
    IReadOnlyList<string>? ProtectedProcesses = null,
    bool RebootAllowed = false,
    int ValidDays = 90);

/// <summary>A package streamed to the server (<c>PUT /packages/stream</c>), identified by its SHA-256.</summary>
public sealed record StreamedPackageResponse(
    Guid PackageId,
    string FileName,
    string Sha256,
    long SizeBytes,
    bool AlreadyStored);

public sealed record CreateDeploymentJobRequest(
    string SiteId,
    Guid ReleaseId,
    IReadOnlyList<Guid> TargetDeviceIds,
    string Policy,
    bool Confirmed);

public sealed record DeploymentTargetDto(
    Guid TargetId,
    Guid JobId,
    Guid DeviceId,
    string Hostname,
    string State,
    int AttemptCount,
    string? LastReasonCode,
    string? LastMessage,
    DateTimeOffset? DeferredUntilUtc,
    DateTimeOffset UpdatedUtc);

public sealed record DeploymentJobDto(
    Guid JobId,
    string SiteId,
    Guid ReleaseId,
    string ProductName,
    string Version,
    string Policy,
    string CreatedBySid,
    DateTimeOffset CreatedUtc,
    IReadOnlyList<DeploymentTargetDto> Targets);

public sealed record AgentPendingDeploymentDto(
    Guid TargetId,
    Guid JobId,
    Guid ReleaseId,
    string Policy,
    string State,
    SignedManifestEnvelopeDto Envelope);

public sealed record AgentSyncResponse(
    DateTimeOffset ServerUtc,
    IReadOnlyList<AgentPendingDeploymentDto> PendingDeployments,
    IReadOnlyList<PortableDetectionRuleDto>? PortableDetections = null);

/// <summary>
/// How agents find a portable tool that has no uninstall entry (e.g. X-Ways Forensics): any of these programs in the
/// managed folder or common tool locations is reported in inventory as <see cref="DisplayName"/> with its file version.
/// </summary>
public sealed record PortableDetectionRuleDto(
    string DisplayName,
    IReadOnlyList<string> ExeNames,
    string? ManagedPath);

public sealed record DeploymentLeaseResponse(
    bool Granted,
    Guid TargetId,
    Guid? LeaseId,
    DateTimeOffset? LeaseExpiresUtc,
    string ReasonCode,
    string? Message);

public sealed record DeploymentEventRequest(
    string State,
    string ReasonCode,
    string? Message = null,
    Guid? LeaseId = null,
    int? ExitCode = null,
    DateTimeOffset? DeferredUntilUtc = null);

public sealed record ProtectionLockStatusDto(
    bool ProtectedModeActive,
    string ReasonCode,
    string? LockedBySid,
    DateTimeOffset? UpdatedUtc);
