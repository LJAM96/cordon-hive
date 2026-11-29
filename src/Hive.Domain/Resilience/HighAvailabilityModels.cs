using Hive.Contracts;

namespace Hive.Domain.Resilience;

public enum ClusterNodeRole
{
    Primary,
    StandbyReadOnly,
    Fenced
}

public enum ClusterHaState
{
    HealthyPrimary,
    DegradedReplication,
    FailoverInProgress,
    RecoveredPrimary,
    FencedUnavailable
}

public enum ReplicationSyncMode
{
    Async,
    Sync
}

public sealed record HaPolicyThresholds(
    double MaxLagSeconds = 30.0,
    long MaxLagBytes = 64L * 1024L * 1024L,
    long MaxWalRetainedBytes = 4L * 1024L * 1024L * 1024L,
    double RpoTargetHours = 24.0,
    double RtoTargetHours = 4.0,
    int WorkerLeaseDurationSeconds = 30);

public sealed record HaGateDecision(
    bool Allowed,
    int SuggestedHttpStatusCode,
    string ReasonCode,
    string Message);

/// <summary>
/// Enforces fenced single-writable-primary failover, split-brain prevention, and
/// fail-closed standby/epoch gating (ADR21, V41).
/// </summary>
public static class ClusterFailoverStateMachine
{
    private static readonly IReadOnlyDictionary<ClusterHaState, ClusterHaState[]> AllowedTransitions =
        new Dictionary<ClusterHaState, ClusterHaState[]>
        {
            [ClusterHaState.HealthyPrimary] = [ClusterHaState.DegradedReplication, ClusterHaState.FailoverInProgress, ClusterHaState.FencedUnavailable],
            [ClusterHaState.DegradedReplication] = [ClusterHaState.HealthyPrimary, ClusterHaState.FailoverInProgress, ClusterHaState.FencedUnavailable],
            [ClusterHaState.FailoverInProgress] = [ClusterHaState.RecoveredPrimary, ClusterHaState.FencedUnavailable],
            [ClusterHaState.RecoveredPrimary] = [ClusterHaState.HealthyPrimary, ClusterHaState.DegradedReplication, ClusterHaState.FailoverInProgress, ClusterHaState.FencedUnavailable],
            [ClusterHaState.FencedUnavailable] = [ClusterHaState.RecoveredPrimary]
        };

    public static bool CanTransition(ClusterHaState from, ClusterHaState to) =>
        AllowedTransitions.TryGetValue(from, out var next) && next.Contains(to);

    public static HaGateDecision ValidatePromotion(
        string? targetPrimaryNodeId,
        string currentPrimaryNodeId,
        long expectedFencingEpoch,
        long currentFencingEpoch,
        bool fencingConfirmed,
        string? oldPrimaryFencedEvidence,
        string? reason)
    {
        if (!fencingConfirmed || string.IsNullOrWhiteSpace(oldPrimaryFencedEvidence))
        {
            return new HaGateDecision(
                false,
                400,
                "fencing_unconfirmed",
                "Explicit fencing confirmation and old primary fence evidence are required; automatic promotion on missed heartbeat alone is forbidden.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return new HaGateDecision(
                false,
                400,
                "reason_required",
                "Operational reason is required for primary promotion.");
        }

        if (expectedFencingEpoch != currentFencingEpoch)
        {
            return new HaGateDecision(
                false,
                409,
                "stale_fencing_epoch",
                $"Expected fencing epoch {expectedFencingEpoch} does not match authoritative epoch {currentFencingEpoch}; split-brain promotion rejected.");
        }

        if (string.IsNullOrWhiteSpace(targetPrimaryNodeId))
        {
            return new HaGateDecision(
                false,
                400,
                "invalid_target_primary",
                "TargetPrimaryNodeId must be specified.");
        }

        if (string.Equals(targetPrimaryNodeId.Trim(), currentPrimaryNodeId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new HaGateDecision(
                false,
                400,
                "invalid_target_primary",
                "TargetPrimaryNodeId must identify the promoted standby node, not the already-active primary.");
        }

        return new HaGateDecision(
            true,
            200,
            "promotion_authorized",
            "Fenced primary promotion prerequisites satisfied.");
    }

    public static HaGateDecision ValidateFailbackRejoin(
        string? rejoiningNodeId,
        string currentPrimaryNodeId,
        long expectedFencingEpoch,
        long currentFencingEpoch,
        bool rewindOrBasebackupVerified,
        string? verificationEvidence)
    {
        if (string.IsNullOrWhiteSpace(rejoiningNodeId))
        {
            return new HaGateDecision(
                false,
                400,
                "invalid_rejoin_node",
                "RejoiningNodeId is required.");
        }

        if (string.Equals(rejoiningNodeId.Trim(), currentPrimaryNodeId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new HaGateDecision(
                false,
                409,
                "cannot_rejoin_active_primary",
                "Active primary node cannot rejoin as a standby without prior fenced failover.");
        }

        if (expectedFencingEpoch != currentFencingEpoch)
        {
            return new HaGateDecision(
                false,
                409,
                "stale_fencing_epoch",
                $"Expected fencing epoch {expectedFencingEpoch} does not match current epoch {currentFencingEpoch}.");
        }

        if (!rewindOrBasebackupVerified || string.IsNullOrWhiteSpace(verificationEvidence))
        {
            return new HaGateDecision(
                false,
                400,
                "rewind_verification_required",
                "Verified pg_rewind or fresh pg_basebackup evidence is required before rejoining a former primary as standby.");
        }

        return new HaGateDecision(
            true,
            200,
            "failback_rejoin_authorized",
            "Former primary verified for clean standby rejoin.");
    }

    public static HaGateDecision ValidateWriteEligibility(
        ClusterNodeRole role,
        ClusterHaState state,
        long requestEpoch,
        long currentEpoch)
    {
        if (role == ClusterNodeRole.StandbyReadOnly)
        {
            return new HaGateDecision(
                false,
                503,
                "standby_read_only_rejected",
                "Node is a read-only standby; authorization and authoritative writes are rejected fail-closed.");
        }

        if (role == ClusterNodeRole.Fenced || state == ClusterHaState.FencedUnavailable)
        {
            return new HaGateDecision(
                false,
                503,
                "node_fenced",
                "Node is fenced and unavailable for authoritative writes or reads.");
        }

        if (requestEpoch < currentEpoch)
        {
            return new HaGateDecision(
                false,
                409,
                "stale_fencing_epoch",
                $"Request epoch {requestEpoch} is older than authoritative fencing epoch {currentEpoch}.");
        }

        return new HaGateDecision(
            true,
            200,
            "writable_primary",
            "Writable primary verified.");
    }
}

public static class ArtifactAndKeyConsistencyValidator
{
    public static (bool ArtifactConsistent, bool EscrowKeyConsistent, string? MismatchDetail) Validate(
        string? expectedArtifactManifestSha256,
        string? actualArtifactManifestSha256,
        int expectedEscrowKeyVersion,
        string? expectedEscrowKeyFingerprintSha256,
        int? actualEscrowKeyVersion,
        string? actualEscrowKeyFingerprintSha256)
    {
        var artifactConsistent = true;
        var alerts = new List<string>();

        if (!string.IsNullOrWhiteSpace(expectedArtifactManifestSha256) &&
            !string.Equals(
                expectedArtifactManifestSha256.Trim(),
                actualArtifactManifestSha256?.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            artifactConsistent = false;
            alerts.Add("artifact_manifest_mismatch");
        }

        var escrowConsistent = true;
        if (actualEscrowKeyVersion.HasValue && actualEscrowKeyVersion.Value != expectedEscrowKeyVersion)
        {
            escrowConsistent = false;
            alerts.Add("escrow_key_version_mismatch");
        }

        if (!string.IsNullOrWhiteSpace(expectedEscrowKeyFingerprintSha256) &&
            !string.Equals(
                expectedEscrowKeyFingerprintSha256.Trim(),
                actualEscrowKeyFingerprintSha256?.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            escrowConsistent = false;
            alerts.Add("escrow_key_fingerprint_mismatch");
        }

        var detail = alerts.Count > 0 ? string.Join(", ", alerts) : null;
        return (artifactConsistent, escrowConsistent, detail);
    }
}

/// <summary>
/// Evaluates replication lag, WAL/slot bounds, and independent encrypted backup/PITR freshness.
/// Explicitly separates standby replication health from independent backup RPO ("replication is not backup").
/// </summary>
public static class ReplicationHealthEvaluator
{
    public static ReplicationHealthDto Evaluate(
        ReportReplicationHealthRequest report,
        HaPolicyThresholds thresholds,
        string? expectedArtifactManifestSha256,
        int expectedEscrowKeyVersion,
        string? expectedEscrowKeyFingerprintSha256,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(thresholds);

        var mode = string.Equals(report.ReplicationMode?.Trim(), "Sync", StringComparison.OrdinalIgnoreCase)
            ? ReplicationSyncMode.Sync.ToString()
            : ReplicationSyncMode.Async.ToString();

        var alerts = new List<string>();
        var lagWithinThreshold = report.StandbyLagSeconds >= 0 &&
                                 report.StandbyLagSeconds <= thresholds.MaxLagSeconds &&
                                 report.StandbyLagBytes >= 0 &&
                                 report.StandbyLagBytes <= thresholds.MaxLagBytes;
        if (!lagWithinThreshold)
        {
            alerts.Add("standby_replication_lag_exceeded");
        }

        var walWithinBound = report.WalRetainedBytes >= 0 &&
                             report.WalRetainedBytes <= thresholds.MaxWalRetainedBytes;
        if (!walWithinBound)
        {
            alerts.Add("wal_retention_bound_exceeded");
        }

        if (!report.SlotActive)
        {
            alerts.Add("replication_slot_inactive");
        }

        // Replication is not backup: independent backup RPO is evaluated even when lag is zero.
        var backupWithinRpo = report.LastIndependentBackupUtc.HasValue &&
                              (nowUtc - report.LastIndependentBackupUtc.Value).TotalHours <= thresholds.RpoTargetHours;
        if (!backupWithinRpo)
        {
            alerts.Add("independent_backup_stale_or_missing");
        }

        var (artifactConsistent, escrowConsistent, _) = ArtifactAndKeyConsistencyValidator.Validate(
            expectedArtifactManifestSha256,
            report.StandbyArtifactManifestSha256,
            expectedEscrowKeyVersion,
            expectedEscrowKeyFingerprintSha256,
            report.StandbyEscrowKeyVersion,
            report.StandbyEscrowKeyFingerprintSha256);

        if (!artifactConsistent)
        {
            alerts.Add("artifact_manifest_mismatch");
        }

        if (!escrowConsistent)
        {
            alerts.Add("escrow_key_consistency_mismatch");
        }

        return new ReplicationHealthDto(
            StandbyNodeId: report.StandbyNodeId.Trim(),
            ReplicationMode: mode,
            StandbyLagSeconds: Math.Max(0, report.StandbyLagSeconds),
            StandbyLagBytes: Math.Max(0, report.StandbyLagBytes),
            WalRetainedBytes: Math.Max(0, report.WalRetainedBytes),
            SlotActive: report.SlotActive,
            LagWithinThreshold: lagWithinThreshold,
            WalWithinBound: walWithinBound,
            BackupWithinRpo: backupWithinRpo,
            ArtifactConsistent: artifactConsistent,
            EscrowKeyConsistent: escrowConsistent,
            Alerts: alerts,
            ReportedAtUtc: nowUtc);
    }
}

public static class RpoRtoEvaluator
{
    public static (bool MeetsRpo, bool MeetsRto) Evaluate(
        double measuredRpoSeconds,
        double measuredRtoSeconds,
        HaPolicyThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        var targetRpoSeconds = thresholds.RpoTargetHours * 3600.0;
        var targetRtoSeconds = thresholds.RtoTargetHours * 3600.0;
        return (
            measuredRpoSeconds >= 0 && measuredRpoSeconds <= targetRpoSeconds,
            measuredRtoSeconds >= 0 && measuredRtoSeconds <= targetRtoSeconds);
    }
}
