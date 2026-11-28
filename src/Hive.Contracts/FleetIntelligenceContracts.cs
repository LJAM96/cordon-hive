namespace Hive.Contracts;

public sealed record CpuHardwareDto(
    string Name,
    int LogicalCores,
    int PhysicalCores,
    double? MaxClockMhz,
    double? TemperatureCelsius,
    bool? IsThrottling,
    string? ReasonIfUnavailable = null);

public sealed record GpuHardwareDto(
    string Name,
    string? DriverVersion,
    long? DedicatedVramBytes,
    double? TemperatureCelsius,
    string? ReasonIfUnavailable = null);

public sealed record MemoryHardwareDto(
    long TotalBytes,
    long? AvailableBytes,
    int? ConfiguredSpeedMhz,
    int? SlotCount,
    string? ReasonIfUnavailable = null);

public sealed record ManagedDiskDto(
    string DiskKey,
    string Model,
    string? FirmwareVersion,
    string? SerialNumber,
    long? CapacityBytes,
    double? TemperatureCelsius,
    int? WearPercentRemaining,
    string HealthStatus,
    string? ReasonIfUnavailable = null);

public sealed record NetworkAdapterDto(
    string AdapterKey,
    string Description,
    string? MacAddress,
    long? LinkSpeedBitsPerSec,
    bool IsUp);

public sealed record SystemBoardHardwareDto(
    string? Manufacturer,
    string? Model,
    string? SerialNumber,
    string? BiosVersion,
    bool? TpmPresent,
    bool? TpmReady,
    bool? SecureBootEnabled);

public sealed record DisplayDeviceDto(
    string DisplayKey,
    string Name,
    int? WidthPx,
    int? HeightPx);

public sealed record HardwareObservationRequest(
    Guid BootId,
    long Sequence,
    DateTimeOffset ObservedAtUtc,
    CpuHardwareDto? Cpu,
    IReadOnlyList<GpuHardwareDto> Gpus,
    MemoryHardwareDto? Memory,
    IReadOnlyList<ManagedDiskDto> ManagedDisks,
    IReadOnlyList<NetworkAdapterDto> NetworkAdapters,
    SystemBoardHardwareDto? SystemBoard,
    IReadOnlyList<DisplayDeviceDto> Displays,
    string Source,
    string Confidence);

public sealed record HardwareChangeDto(
    Guid ChangeId,
    Guid DeviceId,
    string ComponentCategory,
    string ComponentKey,
    string ChangeType,
    string? BeforeJson,
    string? AfterJson,
    string Confidence,
    DateTimeOffset DetectedAtUtc);

public sealed record WorkstationHardwareResponse(
    Guid DeviceId,
    string Hostname,
    HardwareObservationRequest? LatestObservation,
    IReadOnlyList<HardwareChangeDto> RecentChanges);

public sealed record OsObservationRequest(
    Guid BootId,
    long Sequence,
    DateTimeOffset ObservedAtUtc,
    string? Edition,
    string? Architecture,
    string? DisplayVersion,
    int? BuildNumber,
    int? Ubr,
    DateTimeOffset? InstallDateUtc,
    IReadOnlyList<string> ObservedKbs,
    bool? PendingRestart,
    string BitLockerStatus,
    string Source,
    string Confidence);

public sealed record CreateOsPolicyRequest(
    string Name,
    string ScopeSiteId,
    string? TargetEdition,
    string? TargetArchitecture,
    int MinBuildNumber,
    int MinUbr,
    int? MaxBuildNumber,
    int? MaxUbr,
    IReadOnlyList<string> RequiredKbs,
    DateTimeOffset EffectiveFromUtc,
    DateTimeOffset? EffectiveUntilUtc);

public sealed record OsPolicyDto(
    Guid PolicyId,
    string Name,
    string ScopeSiteId,
    string? TargetEdition,
    string? TargetArchitecture,
    int MinBuildNumber,
    int MinUbr,
    int? MaxBuildNumber,
    int? MaxUbr,
    IReadOnlyList<string> RequiredKbs,
    string State,
    int Revision,
    DateTimeOffset EffectiveFromUtc,
    DateTimeOffset? EffectiveUntilUtc,
    string CreatedBySid,
    DateTimeOffset CreatedAtUtc);

public sealed record CreateOsExceptionRequest(
    Guid DeviceId,
    Guid PolicyId,
    string Reason,
    DateTimeOffset ExpiresAtUtc);

public sealed record OsExceptionDto(
    Guid ExceptionId,
    Guid DeviceId,
    Guid PolicyId,
    string Reason,
    string ApprovedBySid,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record WorkstationOsResponse(
    Guid DeviceId,
    string Hostname,
    OsObservationRequest? LatestObservation,
    string ComplianceStatus,
    string ComplianceReason,
    Guid? MatchedPolicyId,
    Guid? ActiveExceptionId,
    DateTimeOffset EvaluatedAtUtc);

public sealed record SanitizedHealthEventDto(
    string Channel,
    string Provider,
    int EventId,
    string Level,
    string Category,
    string SanitisedReason,
    long RecordId,
    long ChannelGeneration,
    DateTimeOffset OccurredAtUtc,
    int OccurrenceCount = 1);

public sealed record HealthEventBatchRequest(
    Guid BootId,
    long Sequence,
    bool LogGapDetected,
    string? GapReason,
    IReadOnlyList<SanitizedHealthEventDto> Events);

public sealed record HealthEventBatchResponse(
    int AcceptedEvents,
    int DuplicateEvents,
    int AlertsRaised);

public sealed record HealthRuleDto(
    Guid RuleId,
    string Channel,
    string Provider,
    int EventId,
    string Category,
    string Severity,
    int WindowMinutes,
    int ThresholdCount,
    bool IsEnabled);

public sealed record CreateHealthRuleRequest(
    string Channel,
    string Provider,
    int EventId,
    string Category,
    string Severity,
    int WindowMinutes,
    int ThresholdCount,
    bool IsEnabled = true);

public sealed record WorkstationHealthResponse(
    Guid DeviceId,
    string Hostname,
    string OverallHealthStatus,
    bool HasRecentLogGap,
    IReadOnlyList<SanitizedHealthEventDto> RecentEvents,
    IReadOnlyList<string> ActiveWarnings);
