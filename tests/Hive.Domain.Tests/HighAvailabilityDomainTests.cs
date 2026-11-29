using Hive.Contracts;
using Hive.Domain.Identity;
using Hive.Domain.Resilience;
using Xunit;

namespace Hive.Domain.Tests;

public sealed class HighAvailabilityDomainTests
{
    [Fact]
    public void ClusterFailoverStateMachine_RejectsUnfencedAutoPromotion_AndStaleEpoch()
    {
        // Auto-promotion without fencing confirmation or evidence is forbidden.
        var unfenced = ClusterFailoverStateMachine.ValidatePromotion(
            targetPrimaryNodeId: "pg-standby-01",
            currentPrimaryNodeId: "pg-primary-01",
            expectedFencingEpoch: 1,
            currentFencingEpoch: 1,
            fencingConfirmed: false,
            oldPrimaryFencedEvidence: "heartbeat-missed",
            reason: "Promote");
        Assert.False(unfenced.Allowed);
        Assert.Equal("fencing_unconfirmed", unfenced.ReasonCode);

        var noEvidence = ClusterFailoverStateMachine.ValidatePromotion(
            targetPrimaryNodeId: "pg-standby-01",
            currentPrimaryNodeId: "pg-primary-01",
            expectedFencingEpoch: 1,
            currentFencingEpoch: 1,
            fencingConfirmed: true,
            oldPrimaryFencedEvidence: " ",
            reason: "Promote");
        Assert.False(noEvidence.Allowed);
        Assert.Equal("fencing_unconfirmed", noEvidence.ReasonCode);

        // Stale fencing epoch prevents split-brain promotion.
        var staleEpoch = ClusterFailoverStateMachine.ValidatePromotion(
            targetPrimaryNodeId: "pg-standby-01",
            currentPrimaryNodeId: "pg-primary-01",
            expectedFencingEpoch: 1,
            currentFencingEpoch: 2,
            fencingConfirmed: true,
            oldPrimaryFencedEvidence: "STONITH power-off verified",
            reason: "Promote");
        Assert.False(staleEpoch.Allowed);
        Assert.Equal(409, staleEpoch.SuggestedHttpStatusCode);
        Assert.Equal("stale_fencing_epoch", staleEpoch.ReasonCode);

        var ok = ClusterFailoverStateMachine.ValidatePromotion(
            targetPrimaryNodeId: "pg-standby-01",
            currentPrimaryNodeId: "pg-primary-01",
            expectedFencingEpoch: 2,
            currentFencingEpoch: 2,
            fencingConfirmed: true,
            oldPrimaryFencedEvidence: "pg-primary-01 fenced via IPMI",
            reason: "Planned switchover");
        Assert.True(ok.Allowed);
    }

    [Fact]
    public void ClusterFailoverStateMachine_RejectsStandbyWrites_FencedNode_AndUnverifiedFailback()
    {
        var standbyWrite = ClusterFailoverStateMachine.ValidateWriteEligibility(
            ClusterNodeRole.StandbyReadOnly,
            ClusterHaState.HealthyPrimary,
            requestEpoch: 1,
            currentEpoch: 1);
        Assert.False(standbyWrite.Allowed);
        Assert.Equal(503, standbyWrite.SuggestedHttpStatusCode);
        Assert.Equal("standby_read_only_rejected", standbyWrite.ReasonCode);

        var fencedWrite = ClusterFailoverStateMachine.ValidateWriteEligibility(
            ClusterNodeRole.Primary,
            ClusterHaState.FencedUnavailable,
            requestEpoch: 1,
            currentEpoch: 1);
        Assert.False(fencedWrite.Allowed);
        Assert.Equal("node_fenced", fencedWrite.ReasonCode);

        var staleWrite = ClusterFailoverStateMachine.ValidateWriteEligibility(
            ClusterNodeRole.Primary,
            ClusterHaState.RecoveredPrimary,
            requestEpoch: 1,
            currentEpoch: 2);
        Assert.False(staleWrite.Allowed);
        Assert.Equal(409, staleWrite.SuggestedHttpStatusCode);

        var unverifiedFailback = ClusterFailoverStateMachine.ValidateFailbackRejoin(
            rejoiningNodeId: "pg-primary-01",
            currentPrimaryNodeId: "pg-standby-01",
            expectedFencingEpoch: 2,
            currentFencingEpoch: 2,
            rewindOrBasebackupVerified: false,
            verificationEvidence: "");
        Assert.False(unverifiedFailback.Allowed);
        Assert.Equal("rewind_verification_required", unverifiedFailback.ReasonCode);

        var verifiedFailback = ClusterFailoverStateMachine.ValidateFailbackRejoin(
            rejoiningNodeId: "pg-primary-01",
            currentPrimaryNodeId: "pg-standby-01",
            expectedFencingEpoch: 2,
            currentFencingEpoch: 2,
            rewindOrBasebackupVerified: true,
            verificationEvidence: "pg_rewind completed at timeline 3");
        Assert.True(verifiedFailback.Allowed);
    }

    [Fact]
    public void ReplicationHealthEvaluator_FlagsStaleIndependentBackupEvenWithZeroStandbyLag_AndDetectsKeyMismatch()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var thresholds = new HaPolicyThresholds(MaxLagSeconds: 30, MaxLagBytes: 10_000_000, MaxWalRetainedBytes: 1_000_000_000, RpoTargetHours: 24, RtoTargetHours: 4);

        // Zero standby lag, active slot, but independent backup is 30h old (>24h RPO) -> alert must fire.
        var staleBackupReport = new ReportReplicationHealthRequest(
            "pg-standby-01",
            "Async",
            StandbyLagSeconds: 0.0,
            StandbyLagBytes: 0,
            WalRetainedBytes: 1024,
            SlotActive: true,
            LastIndependentBackupUtc: now.AddHours(-30),
            LastPitrCheckpointUtc: now.AddMinutes(-5),
            StandbyArtifactManifestSha256: "abc123",
            StandbyEscrowKeyVersion: 1,
            StandbyEscrowKeyFingerprintSha256: "fp1");

        var evaluated = ReplicationHealthEvaluator.Evaluate(
            staleBackupReport,
            thresholds,
            expectedArtifactManifestSha256: "abc123",
            expectedEscrowKeyVersion: 1,
            expectedEscrowKeyFingerprintSha256: "fp1",
            now);

        Assert.True(evaluated.LagWithinThreshold);
        Assert.True(evaluated.WalWithinBound);
        Assert.False(evaluated.BackupWithinRpo);
        Assert.Contains("independent_backup_stale_or_missing", evaluated.Alerts);

        // Key / artifact mismatch triggers explicit alerts.
        var mismatchReport = staleBackupReport with
        {
            LastIndependentBackupUtc = now.AddHours(-2),
            StandbyArtifactManifestSha256 = "wrong-manifest",
            StandbyEscrowKeyVersion = 2
        };

        var mismatchEval = ReplicationHealthEvaluator.Evaluate(
            mismatchReport,
            thresholds,
            expectedArtifactManifestSha256: "abc123",
            expectedEscrowKeyVersion: 1,
            expectedEscrowKeyFingerprintSha256: "fp1",
            now);

        Assert.True(mismatchEval.BackupWithinRpo);
        Assert.False(mismatchEval.ArtifactConsistent);
        Assert.False(mismatchEval.EscrowKeyConsistent);
        Assert.Contains("artifact_manifest_mismatch", mismatchEval.Alerts);
        Assert.Contains("escrow_key_consistency_mismatch", mismatchEval.Alerts);
    }

    [Fact]
    public void RpoRtoEvaluator_AndHaAuthorization_EnforceThresholdsAndGlobalAdminScope()
    {
        var thresholds = new HaPolicyThresholds(RpoTargetHours: 24, RtoTargetHours: 4);
        Assert.Equal((true, true), RpoRtoEvaluator.Evaluate(3600, 120, thresholds));
        Assert.Equal((false, true), RpoRtoEvaluator.Evaluate(25 * 3600, 120, thresholds));
        Assert.Equal((true, false), RpoRtoEvaluator.Evaluate(3600, 5 * 3600, thresholds));

        var globalAdmin = new ActorIdentity("adm", "Admin", new HashSet<HiveRole> { HiveRole.Administrator }, new HashSet<string>(), AllSitesAccess: true);
        var siteAdmin = new ActorIdentity("adm-a", "SiteAdmin", new HashSet<HiveRole> { HiveRole.Administrator }, new HashSet<string> { "site-a" }, AllSitesAccess: false);
        var auditor = new ActorIdentity("aud", "Auditor", new HashSet<HiveRole> { HiveRole.Auditor }, new HashSet<string>(), AllSitesAccess: true);

        Assert.True(ScopeAuthorizationService.CanManageHighAvailability(globalAdmin));
        Assert.False(ScopeAuthorizationService.CanManageHighAvailability(siteAdmin));
        Assert.True(ScopeAuthorizationService.CanViewHighAvailability(auditor));
    }
}
