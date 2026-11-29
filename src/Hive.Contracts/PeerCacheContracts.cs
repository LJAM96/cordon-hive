namespace Hive.Contracts;

public sealed record PeerCacheStatusDto(
    bool Enabled,
    bool KillSwitchActive,
    string? KillSwitchReason,
    DateTimeOffset? KillSwitchUpdatedUtc,
    int ApprovedHostCount,
    int ActiveHostCount,
    int QuarantinedHostCount,
    int ActiveAdvertisementCount,
    int ActiveGrantCount,
    long PeerBytesServedTotal,
    long CentralFallbackCountTotal,
    long CorruptPeerEventsTotal);

public sealed record ApproveCacheHostRequest(
    Guid DeviceId,
    string SecurityZone,
    string EndpointUri,
    string ListenInterface,
    long MaxCacheBytes,
    int MaxBandwidthMbps,
    string RedistributionLicenceRef);

public sealed record CacheHostDto(
    Guid DeviceId,
    string Hostname,
    string SiteId,
    string SecurityZone,
    string EndpointUri,
    string ListenInterface,
    long MaxCacheBytes,
    int MaxBandwidthMbps,
    string RedistributionLicenceRef,
    string ApprovedByUserSid,
    DateTimeOffset ApprovedAtUtc,
    string Status,
    bool IsQuarantined,
    string? QuarantineReason,
    DateTimeOffset? QuarantinedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record WithdrawCacheHostRequest(string Reason);

public sealed record PeerCacheKillSwitchRequest(
    bool EnableKillSwitch,
    bool RevokeActiveGrants,
    string Reason);

public sealed record PeerCacheKillSwitchResponse(
    bool KillSwitchActive,
    int RevokedGrantCount,
    string Reason,
    DateTimeOffset UpdatedAtUtc);

public sealed record AdvertiseCachePackageRequest(
    Guid PackageId,
    string PackageSha256,
    long VerifiedBytes,
    int TtlMinutes,
    int? ChunkSizeBytes = null,
    string? SignedChunkManifestJson = null);

public sealed record CacheAdvertisementDto(
    Guid AdvertisementId,
    Guid SourceDeviceId,
    string SiteId,
    Guid PackageId,
    string PackageSha256,
    long VerifiedBytes,
    int? ChunkSizeBytes,
    DateTimeOffset AdvertisedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    bool IsActive);

public sealed record RequestTransferGrantRequest(
    Guid PackageId,
    string ExpectedSha256,
    string ReceiverSecurityZone,
    bool IsMeteredConnection = false);

public sealed record PackageTransferGrantDto(
    Guid GrantId,
    Guid SourceDeviceId,
    string SourceEndpointUri,
    string SourceCertificateThumbprint,
    Guid ReceiverDeviceId,
    string SiteId,
    string SecurityZone,
    Guid PackageId,
    string PackageSha256,
    long MaxBytes,
    string Nonce,
    long PolicyRevision,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string SignatureBase64,
    string KeyId);

public sealed record TransferGrantIssuanceResponse(
    bool PeerEligible,
    string ReasonCode,
    PackageTransferGrantDto? Grant,
    string CentralFallbackPath,
    string Message);

public sealed record ValidateTransferGrantRequest(
    Guid GrantId,
    Guid ReceiverDeviceId,
    string PackageSha256,
    string Nonce);

public sealed record ValidateTransferGrantResponse(
    bool Valid,
    string ReasonCode,
    long MaxBytes,
    DateTimeOffset? ExpiresAtUtc);

public sealed record ReportTransferEventRequest(
    Guid GrantId,
    Guid SourceDeviceId,
    Guid PackageId,
    string PackageSha256,
    long BytesTransferred,
    long DurationMs,
    bool UsedCentralFallback,
    string Outcome,
    string? ReasonCode,
    bool QuarantineSourceSuggested = false);

public sealed record TransferEventDto(
    Guid EventId,
    Guid GrantId,
    Guid SourceDeviceId,
    Guid ReceiverDeviceId,
    string SiteId,
    Guid PackageId,
    string PackageSha256,
    long BytesTransferred,
    long DurationMs,
    bool UsedCentralFallback,
    string Outcome,
    string? ReasonCode,
    string CorrelationId,
    DateTimeOffset OccurredAtUtc);
