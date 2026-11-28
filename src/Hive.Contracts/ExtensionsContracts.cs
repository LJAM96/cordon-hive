namespace Hive.Contracts;

public sealed record PublisherPublishRequest(
    string Type,
    string Priority,
    string Title,
    string SafeSummary,
    string TargetType,
    string TargetKey,
    DateTimeOffset? DueAtUtc = null,
    string? CorrelationId = null);

public sealed record PublisherPublishResponse(
    Guid NotificationId,
    string SourceId,
    DateTimeOffset CreatedAtUtc);

public sealed record RegisteredPublisherDto(
    string SourceId,
    string DisplayName,
    IReadOnlyList<string> AllowedTypes,
    IReadOnlyList<string> AllowedSiteIds,
    bool AllSitesAccess,
    bool IsEnabled);

public sealed record TelemetryTrendBucketDto(
    DateTimeOffset BucketStartUtc,
    double? AvgCpuPercent,
    double? MaxCpuPercent,
    double? AvgMemoryUsedPercent,
    double? MaxMemoryUsedPercent,
    double? AvgDiskActivePercent,
    int SampleCount);

public sealed record WorkstationHistoryResponse(
    Guid DeviceId,
    string Hostname,
    int RangeHours,
    int BucketMinutes,
    IReadOnlyList<TelemetryTrendBucketDto> TelemetryBuckets,
    IReadOnlyList<AuditEventDto> RecentAuditEvents);

public sealed record RemoteAssistanceOfferRequest(
    string Reason,
    bool RequireUserConsent = true);

public sealed record RemoteAssistanceOfferResponse(
    Guid SessionId,
    Guid DeviceId,
    string Hostname,
    string Mode,
    bool Allowed,
    string? DenyReason,
    string? InvitationCommand,
    DateTimeOffset ExpiresAtUtc,
    IReadOnlyList<string> Warnings);
