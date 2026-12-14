namespace Hive.Contracts;

public static class IpcMessageTypes
{
    public const string Hello = "hello";
    public const string GetStatus = "get_status";
    public const string GetLocalTelemetry = "get_local_telemetry";
    public const string GetProtectionLock = "get_protection_lock";
    public const string SetProtectionLock = "set_protection_lock";
    public const string RequestEligibleUpdate = "request_eligible_update";
    public const string BrokerInstall = "broker_install";
    public const string GetResilienceStatus = "get_resilience_status";
    public const string RequestUserSession = "request_user_session";
    public const string Error = "error";
}

/// <summary>
/// Agent-vouched sign-in result returned over the local user pipe. The agent derives the caller
/// identity (SID, groups, account name) from OS impersonation, forwards it to the server over its
/// device-certificate channel, and relays the issued session back to the calling process only.
/// </summary>
public sealed record IpcUserSessionResponse(
    string ApiBaseUrl,
    LoginResponse Session);

public sealed record IpcEnvelope(
    int Version,
    string MessageType,
    string CorrelationId,
    string PayloadJson);

public sealed record IpcHelloRequest(
    int ClientVersion,
    string ClientName);

public sealed record IpcHelloResponse(
    int ServerVersion,
    string AgentVersion,
    string AuthenticatedCallerSid);

public sealed record IpcAgentStatusResponse(
    Guid? DeviceId,
    string EnrollmentState,
    string ConnectivityState,
    DateTimeOffset? LastHeartbeatUtc,
    long PolicyRevision,
    bool ProtectedModeActive,
    int PendingQueueCount,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? PendingAppUpdateVersion = null);

public sealed record IpcProtectionLockRequest(
    bool Enable,
    string ReasonCode);

/// <summary>
/// Strictly typed install permit for the restricted broker.
/// Never accepts executable paths, shell strings, or arbitrary arguments.
/// </summary>
public sealed record BrokerInstallRequest(
    Guid TargetId,
    Guid ReleaseId,
    string ManifestDigest,
    Guid LeaseId);

public sealed record BrokerInstallResult(
    bool Accepted,
    string ReasonCode,
    string? Message);

public sealed record IpcLocalTelemetryResponse(
    MetricSampleDto? LatestSample,
    IReadOnlyList<VolumeSnapshotDto> Volumes,
    ProcessSnapshotDto? LatestProcessSnapshot,
    string ConnectivityState,
    DateTimeOffset? LastHeartbeatUtc);

public sealed record IpcProtectionLockResponse(
    bool ProtectedModeActive,
    string ReasonCode,
    string? LockedBySid,
    DateTimeOffset? UpdatedUtc);
