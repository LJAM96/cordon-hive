namespace Hive.Contracts;

public sealed record ResilientEventEnvelopeDto(
    Guid EventId,
    Guid DeviceId,
    Guid BootId,
    long SequenceNumber,
    string ItemType,
    string Source,
    int SchemaVersion,
    bool IsCritical,
    DateTimeOffset OccurredAtUtc,
    DateTimeOffset? ReceivedAtUtc,
    string PayloadJson);

public sealed record LocalQueueHealthDto(
    int TotalPendingCount,
    int CriticalPendingCount,
    int RoutinePendingCount,
    long TotalPendingBytes,
    long MaxQueueBytes,
    long DroppedRoutineCount,
    long DroppedExpiredCount,
    long CoalescedCount,
    bool CriticalPersistenceDegraded,
    string? DegradedReason,
    DateTimeOffset? LastSuccessfulSyncUtc,
    DateTimeOffset? OldestPendingOccurredUtc,
    DateTimeOffset CapturedAtUtc);

public sealed record IngestResilientEventsRequest(
    IReadOnlyList<ResilientEventEnvelopeDto> Events,
    LocalQueueHealthDto? QueueHealth = null);

public sealed record ResilientEventRejectionDto(
    Guid EventId,
    string ReasonCode,
    string Message);

public sealed record IngestResilientEventsResponse(
    int AcceptedCount,
    int DuplicateCount,
    int RejectedCount,
    IReadOnlyList<Guid> AcknowledgedEventIds,
    IReadOnlyList<ResilientEventRejectionDto> Rejections,
    DateTimeOffset ServerUtc,
    long PolicyRevision,
    bool DeploymentsPaused,
    int RecommendedRetryAfterSeconds = 0);

public sealed record ReconnectNegotiationRequest(
    string AgentVersion,
    int ProtocolVersion,
    Guid BootId,
    long LocalPolicyRevision,
    LocalQueueHealthDto QueueHealth);

public sealed record ReconnectNegotiationResponse(
    bool Compatible,
    int ServerProtocolVersion,
    long CurrentPolicyRevision,
    bool DeploymentsPaused,
    bool PeerCacheEnabled,
    int MaxBatchSize,
    int SuggestedDelaySeconds,
    bool RequiresSnapshotReset,
    DateTimeOffset ServerUtc,
    IReadOnlyList<string> InvalidatedLeaseReasons);

public sealed record UserIntentSubmissionDto(
    string IntentId,
    string UserSid,
    string ResourceType,
    Guid ResourceId,
    long ExpectedVersion,
    string IdempotencyKey,
    DateTimeOffset QueuedAtUtc);

public sealed record UserIntentConflictDto(
    string IntentId,
    string ResourceType,
    Guid ResourceId,
    long ExpectedVersion,
    long CurrentVersion,
    string ReasonCode,
    string Message,
    bool RequiresUserReview);

public sealed record ValidateUserIntentsRequest(
    IReadOnlyList<UserIntentSubmissionDto> Intents);

public sealed record ValidateUserIntentsResponse(
    IReadOnlyList<string> EligibleIntentIds,
    IReadOnlyList<UserIntentConflictDto> Conflicts,
    DateTimeOffset ServerUtc);

public sealed record CapacitySnapshotDto(
    DateTimeOffset CapturedAtUtc,
    string StorageProvider,
    int TotalDevices,
    int OnlineDevices,
    int StaleOrOfflineDevices,
    int DevicesWithDegradedQueues,
    long TotalReportedPendingQueueItems,
    long TotalReportedDroppedRoutineItems,
    long PendingOutboxEvents,
    long DeduplicatedEventsTotal,
    long ActiveDeploymentLeases,
    int ReconnectThrottleLimitPerMinute,
    int CurrentReconnectWindowCount,
    double EstimatedDailySamplesAt10s,
    DateTimeOffset? LastTelemetryPruneUtc);

public sealed record IpcResilienceStatusResponse(
    string ConnectivityState,
    DateTimeOffset? LastSuccessfulSyncUtc,
    DateTimeOffset LocalClockUtc,
    DateTimeOffset? LastCentralTimestampUtc,
    LocalQueueHealthDto QueueHealth,
    bool PrivilegedWorkBlocked,
    string? PrivilegedWorkBlockReason);
