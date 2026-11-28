namespace Hive.Contracts;

public sealed record ComponentReleaseManifestDto(
    Guid ReleaseId,
    string Component,
    string Version,
    string Architecture,
    long MonotonicSequence,
    int MinOsBuild,
    string MinServerProtocolVersion,
    string MaxServerProtocolVersion,
    int MinIpcVersion,
    Guid PackageId,
    string PackageSha256,
    long PackageSizeBytes,
    string InstallProfile,
    string? ExpectedAuthenticodeThumbprint,
    IReadOnlyList<string> Dependencies,
    string? RecoveryReference,
    string KeyId,
    DateTimeOffset IssuedUtc,
    DateTimeOffset ExpiresUtc);

public sealed record SignedComponentManifestEnvelopeDto(
    ComponentReleaseManifestDto Manifest,
    string ManifestCanonicalJson,
    string SignatureBase64,
    string Algorithm,
    string PublicKeyPem);

public sealed record CreateComponentReleaseRequest(
    string Component,
    string Version,
    string Architecture,
    long MonotonicSequence,
    int MinOsBuild,
    string MinServerProtocolVersion,
    string MaxServerProtocolVersion,
    int MinIpcVersion,
    Guid PackageId,
    string PackageSha256,
    long PackageSizeBytes,
    string InstallProfile,
    string? ExpectedAuthenticodeThumbprint = null,
    IReadOnlyList<string>? Dependencies = null,
    string? RecoveryReference = null,
    int ValidDays = 90);

public sealed record ComponentReleaseDto(
    Guid ReleaseId,
    string Component,
    string Version,
    string Architecture,
    long MonotonicSequence,
    string ApprovalState,
    string CreatedBySid,
    string? ApprovedBySid,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ApprovedAtUtc,
    SignedComponentManifestEnvelopeDto? SignedEnvelope,
    bool IsRevoked,
    string? RevocationReason);

public sealed record RevokeComponentReleaseRequest(string Reason);

public sealed record CreateUpdateRingRequest(
    string Name,
    string SiteId,
    string Stage,
    int MaxConcurrentDevices = 5,
    int FailurePauseThreshold = 2);

public sealed record UpdateRingDto(
    Guid RingId,
    string Name,
    string SiteId,
    string Stage,
    int MaxConcurrentDevices,
    int FailurePauseThreshold,
    bool IsPaused,
    int FailureCount,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record AssignComponentRolloutRequest(
    Guid ReleaseId,
    Guid RingId,
    IReadOnlyList<Guid> TargetDeviceIds,
    bool Confirmed,
    bool AllowRollback = false,
    string? RollbackPermitReason = null,
    int RollbackPermitValidHours = 24);

public sealed record ComponentRollbackPermitDto(
    Guid PermitId,
    Guid TargetDeviceId,
    Guid TargetReleaseId,
    string Component,
    long FromSequence,
    long ToSequence,
    string Reason,
    string ApprovedBySid,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record ComponentUpdateAttemptDto(
    Guid AttemptId,
    Guid ReleaseId,
    Guid RingId,
    Guid DeviceId,
    string Component,
    string Version,
    long MonotonicSequence,
    string State,
    string? LastReasonCode,
    Guid? RollbackPermitId,
    DateTimeOffset UpdatedAtUtc);

public sealed record AgentPendingComponentUpdateDto(
    Guid AttemptId,
    Guid ReleaseId,
    Guid RingId,
    string Component,
    string Version,
    long MonotonicSequence,
    string State,
    SignedComponentManifestEnvelopeDto Envelope,
    ComponentRollbackPermitDto? RollbackPermit);

public sealed record OfflineTrustBundleDto(
    string BundleVersion,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    IReadOnlyList<string> TrustedPublicKeyPems,
    IReadOnlyList<string> RevokedKeyIds);

public sealed record AgentComponentSyncResponse(
    DateTimeOffset ServerUtc,
    OfflineTrustBundleDto TrustBundle,
    IReadOnlyList<AgentPendingComponentUpdateDto> PendingUpdates);

public sealed record ComponentUpdateEventRequest(
    string State,
    string ReasonCode,
    string? ObservedVersion = null,
    bool LocalSafetyStatePreserved = true,
    string? Message = null);
