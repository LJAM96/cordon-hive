namespace Hive.Contracts;

public sealed record WorkerLeaseDto(
    string LeaseName,
    string HolderInstanceId,
    long FencingEpoch,
    DateTimeOffset AcquiredAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record ClusterTopologyStatusDto(
    bool Enabled,
    string InstanceId,
    string ClusterRole,
    string ClusterState,
    string PrimaryNodeId,
    long FencingEpoch,
    bool IsWritablePrimary,
    string ReplicationMode,
    double? StandbyLagSeconds,
    long? StandbyLagBytes,
    long? WalRetainedBytes,
    long MaxWalRetainedBytes,
    bool ReplicationSlotHealthy,
    DateTimeOffset? LastIndependentBackupUtc,
    DateTimeOffset? LastPitrCheckpointUtc,
    double RpoTargetHours,
    double RtoTargetHours,
    bool BackupWithinRpo,
    bool ArtifactManifestConsistent,
    bool EscrowKeyConsistent,
    int ActiveEscrowKeyVersion,
    bool DeploymentsPaused,
    bool PeerCacheKillSwitchActive,
    DateTimeOffset? LastFailoverUtc,
    IReadOnlyList<string> ActiveAlerts,
    IReadOnlyList<WorkerLeaseDto> ActiveWorkerLeases,
    DateTimeOffset CapturedAtUtc);

public sealed record ReportReplicationHealthRequest(
    string StandbyNodeId,
    string ReplicationMode,
    double StandbyLagSeconds,
    long StandbyLagBytes,
    long WalRetainedBytes,
    bool SlotActive,
    DateTimeOffset? LastIndependentBackupUtc,
    DateTimeOffset? LastPitrCheckpointUtc,
    string? StandbyArtifactManifestSha256,
    int? StandbyEscrowKeyVersion,
    string? StandbyEscrowKeyFingerprintSha256);

public sealed record ReplicationHealthDto(
    string StandbyNodeId,
    string ReplicationMode,
    double StandbyLagSeconds,
    long StandbyLagBytes,
    long WalRetainedBytes,
    bool SlotActive,
    bool LagWithinThreshold,
    bool WalWithinBound,
    bool BackupWithinRpo,
    bool ArtifactConsistent,
    bool EscrowKeyConsistent,
    IReadOnlyList<string> Alerts,
    DateTimeOffset ReportedAtUtc);

public sealed record PromotePrimaryRequest(
    string TargetPrimaryNodeId,
    long ExpectedFencingEpoch,
    bool FencingConfirmed,
    string OldPrimaryFencedEvidence,
    string Reason,
    bool VerifyArtifactAndKeyConsistency = true,
    string? TargetArtifactManifestSha256 = null,
    int? TargetEscrowKeyVersion = null,
    string? TargetEscrowKeyFingerprintSha256 = null);

public sealed record PromotePrimaryResponse(
    bool Promoted,
    string ClusterState,
    string NewPrimaryNodeId,
    long NewFencingEpoch,
    int InvalidatedDeploymentLeases,
    int RevokedPeerCacheGrants,
    bool EmergencyStopRechecked,
    bool ResyncHintEmitted,
    double MeasuredFailoverDurationSeconds,
    string Message,
    DateTimeOffset PromotedAtUtc);

public sealed record FailbackRejoinRequest(
    string RejoiningNodeId,
    long ExpectedFencingEpoch,
    bool RewindOrBasebackupVerified,
    string VerificationEvidence,
    string Reason);

public sealed record FailbackRejoinResponse(
    bool Accepted,
    string RejoiningNodeId,
    string AssignedRole,
    long CurrentFencingEpoch,
    string Message,
    DateTimeOffset CompletedAtUtc);

public sealed record ClusterResyncCursorDto(
    long FencingEpoch,
    string PrimaryNodeId,
    long PendingOutboxCount,
    bool DeploymentsPaused,
    bool PeerCacheKillSwitchActive,
    bool PollingFallbackRecommended,
    DateTimeOffset? LastFailoverUtc,
    DateTimeOffset ServerUtc);

public sealed record RpoRtoDrillRecordDto(
    Guid DrillId,
    string DrillType,
    double MeasuredRpoSeconds,
    double MeasuredRtoSeconds,
    double TargetRpoSeconds,
    double TargetRtoSeconds,
    bool MeetsRpo,
    bool MeetsRto,
    bool ArtifactVerified,
    bool EscrowKeyVersionVerified,
    bool NoDuplicatePrivilegedEffects,
    string ConductedBySid,
    string Notes,
    DateTimeOffset RecordedAtUtc);

public sealed record RecordRpoRtoDrillRequest(
    string DrillType,
    double MeasuredRpoSeconds,
    double MeasuredRtoSeconds,
    bool ArtifactVerified,
    bool EscrowKeyVersionVerified,
    bool NoDuplicatePrivilegedEffects,
    string Notes);
