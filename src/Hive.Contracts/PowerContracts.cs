namespace Hive.Contracts;

public sealed record ReportWakeCapabilityRequest(
    string InterfaceName,
    string MacAddress,
    string SubnetCidr,
    string BroadcastAddress,
    string SleepCapability,
    string HibernateCapability,
    string ShutdownCapability,
    bool IsWiredEthernet);

public sealed record ApproveWakeCapabilityRequest(
    string ApprovedMacAddress,
    string ApprovedSubnetCidr,
    string ApprovedBroadcastAddress,
    bool IsApprovedRelay,
    string? RelayZoneTag = null);

public sealed record WakeCapabilityDto(
    Guid DeviceId,
    string SiteId,
    string InterfaceName,
    string MacAddress,
    string SubnetCidr,
    string BroadcastAddress,
    string SleepCapability,
    string HibernateCapability,
    string ShutdownCapability,
    bool IsWiredEthernet,
    bool IsApproved,
    bool IsApprovedRelay,
    string? RelayZoneTag,
    string? ApprovedBySid,
    DateTimeOffset UpdatedAtUtc);

public sealed record CreateWakeRequest(
    string Reason,
    DateTimeOffset? ScheduledForUtc = null,
    int ExpiryMinutes = 15,
    bool FollowUpRdpRequested = false,
    string? IdempotencyKey = null);

public sealed record BulkWakeRequest(
    string SiteId,
    IReadOnlyList<Guid> TargetDeviceIds,
    string Reason,
    bool Confirmed,
    DateTimeOffset? ScheduledForUtc = null,
    int ExpiryMinutes = 15,
    string? IdempotencyKey = null);

public sealed record WakeRequestDto(
    Guid WakeRequestId,
    Guid TargetDeviceId,
    string TargetHostname,
    string SiteId,
    string State,
    string Reason,
    string RequestedBySid,
    Guid? AssignedRelayDeviceId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ScheduledForUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? SentAtUtc,
    DateTimeOffset? ConfirmedAtUtc,
    bool FollowUpRdpRequested,
    string? LastMessage);

public sealed record BulkWakeResponse(
    Guid BatchId,
    int AcceptedCount,
    int RejectedCount,
    IReadOnlyList<WakeRequestDto> Requests,
    IReadOnlyList<string> Rejections);

public sealed record WakeRelayPermitDto(
    Guid PermitId,
    Guid WakeRequestId,
    Guid RelayDeviceId,
    Guid TargetDeviceId,
    string TargetMacAddress,
    string ApprovedSubnetCidr,
    string ApprovedBroadcastAddress,
    int UdpPort,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string SignatureBase64,
    string KeyId);

public sealed record AgentWakePermitsResponse(
    DateTimeOffset ServerUtc,
    string PermitSigningPublicKeyPem,
    IReadOnlyList<WakeRelayPermitDto> Permits);

public sealed record ReportWakeAttemptRequest(
    Guid PermitId,
    string Outcome,
    string? Message = null);
