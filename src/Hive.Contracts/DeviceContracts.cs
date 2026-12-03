using System.Text.Json.Serialization;

namespace Hive.Contracts;

public sealed record ObservedSessionDto(
    int SessionId,
    string? UserSid,
    string SessionState,
    DateTimeOffset ObservedAtUtc);

public sealed record HeartbeatRequest(
    Guid BootId,
    string AgentVersion,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<ObservedSessionDto> Sessions,
    string? Hostname,
    bool ProtectedModeActive = false,
    string? ProtectedModeReason = null);

public sealed record HeartbeatResponse(
    long PolicyRevision,
    DateTimeOffset ServerTimeUtc,
    int NextHeartbeatSeconds);

public sealed record DeviceSummaryDto(
    Guid DeviceId,
    string SiteId,
    string Hostname,
    string? AssetNumber,
    string? AssignedUserSid,
    string EnrollmentState,
    string ConnectivityState,
    DateTimeOffset? LastSeenUtc,
    long PolicyRevision,
    long RowVersion,
    string? AgentVersion,
    string? AssignedUserDisplayName = null,
    bool ProtectedModeActive = false,
    string? ProtectedModeReason = null,
    double? CpuPercent = null,
    double? MemoryUsedPercent = null,
    long? MemoryUsedBytes = null,
    long? MemoryTotalBytes = null,
    double? GpuPercent = null,
    double? FullestVolumeUsedPercent = null,
    string? FullestVolumeId = null,
    long? FullestVolumeFreeBytes = null,
    long? FullestVolumeTotalBytes = null,
    DateTimeOffset? TelemetrySampledAtUtc = null,
    DateTimeOffset? VolumesObservedAtUtc = null,
    string? Alias = null,
    string? AssignmentMode = null)
{
    /// <summary>The admin-given alias when set, otherwise the computer name.</summary>
    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? Hostname : Alias;
}

public sealed record DeviceAssignmentHistoryDto(
    Guid AssignmentId,
    Guid DeviceId,
    string? UserSid,
    string AssignedBySid,
    DateTimeOffset ValidFromUtc,
    DateTimeOffset? ValidToUtc);

public sealed record DeviceDetailDto(
    Guid DeviceId,
    string SiteId,
    string Hostname,
    string? AssetNumber,
    string? AssignedUserSid,
    string EnrollmentState,
    string ConnectivityState,
    DateTimeOffset? LastSeenUtc,
    DateTimeOffset EnrolledAtUtc,
    Guid? BootId,
    string? AgentVersion,
    long PolicyRevision,
    long RowVersion,
    IReadOnlyList<ObservedSessionDto> ActiveSessions,
    IReadOnlyList<DeviceAssignmentHistoryDto> AssignmentHistory,
    string? AssignedUserDisplayName = null,
    string? Alias = null,
    string? AssignmentMode = null,
    IReadOnlyList<DeviceSignInSummaryDto>? FrequentUsers = null)
{
    /// <summary>The admin-given alias when set, otherwise the computer name.</summary>
    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? Hostname : Alias;
}

/// <summary>How often a user signed in to a workstation recently (drives automatic assignment).</summary>
public sealed record DeviceSignInSummaryDto(
    string UserSid,
    string? AccountName,
    string? DisplayName,
    int SignIns,
    DateTimeOffset LastSignInAtUtc);

/// <summary>
/// <c>PUT /workstations/{id}/profile</c>: Alias null or empty clears it; AssignmentMode is "Automatic"
/// (assign to the most frequent signed-in user) or "Manual" (keep the administrator's choice). Null leaves a field as is.
/// </summary>
public sealed record UpdateDeviceProfileRequest(
    string? Alias,
    string? AssignmentMode,
    bool UpdateAlias = true);

/// <summary>A Windows user signed in on the device, as read by the agent from the session's own token.</summary>
public sealed record AgentSignedInUserDto(
    string UserSid,
    string? AccountName,
    string? DisplayName,
    DateTimeOffset? LogonAtUtc,
    string SessionState);

/// <summary><c>PUT /agent/sign-ins</c>: the users currently signed in on the reporting device.</summary>
public sealed record AgentSignInReportRequest(
    IReadOnlyList<AgentSignedInUserDto> Users);

public sealed record UpdateAssignmentRequest(
    string? AssetNumber,
    string? AssignedUserSid,
    long ExpectedRowVersion);

public sealed record RevokeDeviceRequest(
    string Reason);
