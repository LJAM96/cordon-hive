using System.Diagnostics;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Identity;
using Hive.Domain.Resilience;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Hive.Server.Services;
using Microsoft.Extensions.Options;

namespace Hive.Server.Endpoints;

public static class HighAvailabilityEndpoints
{
    public static RouteGroupBuilder MapHighAvailabilityEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/ha/status", GetHaStatus)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/ha/replication-health", ReportReplicationHealth)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/ha/failover/promote", PromotePrimary)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/ha/failback/rejoin", FailbackRejoin)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/ha/resync-cursor", GetResyncCursor)
            .RequireAuthorization(HiveAuthPolicies.UserOrDevice);

        api.MapPost("/ha/drills", RecordDrill)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/ha/drills", ListDrills)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> GetHaStatus(
        HttpContext context,
        IHighAvailabilityRepository haRepository,
        IOptions<HighAvailabilityOptions> haOptionsAccessor,
        DeploymentControlState deploymentControlState,
        PeerCacheControlState peerCacheControlState,
        EscrowVaultService escrowVaultService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewHighAvailability(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view high availability topology.");
        }

        var options = haOptionsAccessor.Value;
        var thresholds = options.ToThresholds();
        var nowUtc = timeProvider.GetUtcNow();
        var state = await haRepository.GetFencingStateAsync(options.PrimaryNodeId, nowUtc, cancellationToken);
        var activeLeases = await haRepository.ListActiveWorkerLeasesAsync(nowUtc, cancellationToken);
        var snapshots = await haRepository.ListReplicationHealthAsync(cancellationToken);
        var latest = snapshots.FirstOrDefault();

        var alerts = new List<string>();
        var role = options.ParsedNodeRole;
        var isWritablePrimary = role == ClusterNodeRole.Primary &&
                                !string.Equals(state.ClusterState, nameof(ClusterHaState.FencedUnavailable), StringComparison.OrdinalIgnoreCase);

        if (!isWritablePrimary)
        {
            alerts.Add($"node_not_writable_primary:{role}");
        }

        if (latest is not null)
        {
            alerts.AddRange(latest.Health.Alerts);
        }

        var instanceId = string.IsNullOrWhiteSpace(options.InstanceId) ? Environment.MachineName : options.InstanceId.Trim();

        return Results.Ok(new ClusterTopologyStatusDto(
            Enabled: options.Enabled,
            InstanceId: instanceId,
            ClusterRole: role.ToString(),
            ClusterState: state.ClusterState,
            PrimaryNodeId: state.PrimaryNodeId,
            FencingEpoch: state.FencingEpoch,
            IsWritablePrimary: isWritablePrimary,
            ReplicationMode: latest?.Health.ReplicationMode ?? "None",
            StandbyLagSeconds: latest?.Health.StandbyLagSeconds,
            StandbyLagBytes: latest?.Health.StandbyLagBytes,
            WalRetainedBytes: latest?.Health.WalRetainedBytes,
            MaxWalRetainedBytes: thresholds.MaxWalRetainedBytes,
            ReplicationSlotHealthy: latest?.Health.SlotActive ?? true,
            LastIndependentBackupUtc: latest?.LastIndependentBackupUtc,
            LastPitrCheckpointUtc: latest?.LastPitrCheckpointUtc,
            RpoTargetHours: thresholds.RpoTargetHours,
            RtoTargetHours: thresholds.RtoTargetHours,
            BackupWithinRpo: latest?.Health.BackupWithinRpo ?? false,
            ArtifactManifestConsistent: latest?.Health.ArtifactConsistent ?? true,
            EscrowKeyConsistent: latest?.Health.EscrowKeyConsistent ?? true,
            ActiveEscrowKeyVersion: escrowVaultService.ActiveKeyVersion,
            DeploymentsPaused: deploymentControlState.DeploymentsPaused || state.DeploymentsPaused,
            PeerCacheKillSwitchActive: peerCacheControlState.KillSwitchActive || state.PeerCacheKillSwitch,
            LastFailoverUtc: state.LastFailoverUtc,
            ActiveAlerts: alerts.Distinct(StringComparer.Ordinal).ToArray(),
            ActiveWorkerLeases: activeLeases,
            CapturedAtUtc: nowUtc));
    }

    private static async Task<IResult> ReportReplicationHealth(
        ReportReplicationHealthRequest? request,
        HttpContext context,
        IHighAvailabilityRepository haRepository,
        IOptions<HighAvailabilityOptions> haOptionsAccessor,
        EscrowVaultService escrowVaultService,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageHighAvailability(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only global Administrators may report or update HA replication health.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.StandbyNodeId))
        {
            return HiveApiEndpoints.ValidationProblem("StandbyNodeId is required.");
        }

        var options = haOptionsAccessor.Value;
        var thresholds = options.ToThresholds();
        var nowUtc = timeProvider.GetUtcNow();

        var evaluated = ReplicationHealthEvaluator.Evaluate(
            request,
            thresholds,
            options.ArtifactManifestSha256,
            escrowVaultService.ActiveKeyVersion,
            escrowVaultService.KeyFingerprintSha256,
            nowUtc);

        await haRepository.UpsertReplicationHealthAsync(
            evaluated,
            request.LastIndependentBackupUtc,
            request.LastPitrCheckpointUtc,
            cancellationToken);

        var targetState = evaluated.Alerts.Count == 0
            ? nameof(ClusterHaState.HealthyPrimary)
            : nameof(ClusterHaState.DegradedReplication);
        await haRepository.SetClusterStateAsync(options.PrimaryNodeId, targetState, nowUtc, cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "HaReplicationHealthReported",
                "HighAvailability",
                evaluated.StandbyNodeId,
                evaluated.Alerts.Count == 0 ? "Success" : "Degraded",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    mode = evaluated.ReplicationMode,
                    lagSeconds = evaluated.StandbyLagSeconds,
                    walRetainedBytes = evaluated.WalRetainedBytes,
                    backupWithinRpo = evaluated.BackupWithinRpo,
                    artifactConsistent = evaluated.ArtifactConsistent,
                    escrowKeyConsistent = evaluated.EscrowKeyConsistent,
                    alerts = evaluated.Alerts
                })),
            cancellationToken);

        return Results.Ok(evaluated);
    }

    private static async Task<IResult> PromotePrimary(
        PromotePrimaryRequest? request,
        HttpContext context,
        IHighAvailabilityRepository haRepository,
        IDeploymentRepository deploymentRepository,
        IPeerCacheRepository peerCacheRepository,
        IOutboxRepository outboxRepository,
        IAuditRepository auditRepository,
        DeploymentControlState deploymentControlState,
        PeerCacheControlState peerCacheControlState,
        EscrowVaultService escrowVaultService,
        IOptions<HighAvailabilityOptions> haOptionsAccessor,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageHighAvailability(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only global Administrators may authorize fenced primary promotion.");
        }

        if (request is null)
        {
            return HiveApiEndpoints.ValidationProblem("Promotion request payload is required.");
        }

        var options = haOptionsAccessor.Value;
        var nowUtc = timeProvider.GetUtcNow();
        var currentState = await haRepository.GetFencingStateAsync(options.PrimaryNodeId, nowUtc, cancellationToken);

        var gate = ClusterFailoverStateMachine.ValidatePromotion(
            request.TargetPrimaryNodeId,
            currentState.PrimaryNodeId,
            request.ExpectedFencingEpoch,
            currentState.FencingEpoch,
            request.FencingConfirmed,
            request.OldPrimaryFencedEvidence,
            request.Reason);

        if (!gate.Allowed)
        {
            return HiveApiEndpoints.Problem(gate.SuggestedHttpStatusCode, gate.ReasonCode, gate.Message);
        }

        if (request.VerifyArtifactAndKeyConsistency)
        {
            var (artifactOk, escrowOk, detail) = ArtifactAndKeyConsistencyValidator.Validate(
                options.ArtifactManifestSha256,
                request.TargetArtifactManifestSha256,
                escrowVaultService.ActiveKeyVersion,
                escrowVaultService.KeyFingerprintSha256,
                request.TargetEscrowKeyVersion,
                request.TargetEscrowKeyFingerprintSha256);

            if (!artifactOk || !escrowOk)
            {
                return HiveApiEndpoints.Problem(
                    StatusCodes.Status409Conflict,
                    "ha_consistency_mismatch",
                    $"Target primary failed artifact/escrow key consistency verification ({detail}).");
            }
        }

        var (promoted, updatedState) = await haRepository.TryPromotePrimaryAsync(
            options.PrimaryNodeId,
            request.TargetPrimaryNodeId,
            request.ExpectedFencingEpoch,
            nowUtc,
            cancellationToken);

        if (!promoted)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "stale_fencing_epoch",
                $"Fencing epoch changed concurrently (current epoch {updatedState.FencingEpoch}); split-brain promotion aborted.");
        }

        // Invalidate uncertain in-flight privileged leases & peer cache grants after failover.
        var invalidatedDeploymentLeases = await deploymentRepository.InvalidateAllActiveLeasesAsync(
            $"ha_failover_epoch_{updatedState.FencingEpoch}",
            nowUtc,
            cancellationToken);

        var revokedPeerGrants = await peerCacheRepository.RevokeAllActiveGrantsAsync(
            $"ha_failover_epoch_{updatedState.FencingEpoch}",
            nowUtc,
            cancellationToken);

        // Re-synchronize emergency stop and peer cache kill switch flags from durable cluster state.
        if (updatedState.DeploymentsPaused && !deploymentControlState.DeploymentsPaused)
        {
            deploymentControlState.Update(
                true,
                updatedState.DeploymentsPauseReason,
                updatedState.DeploymentsPausedBySid ?? actor.UserSid,
                updatedState.DeploymentsPausedAtUtc ?? nowUtc);
        }
        else if (deploymentControlState.DeploymentsPaused && !updatedState.DeploymentsPaused)
        {
            var snap = deploymentControlState.GetSnapshot();
            await haRepository.SaveControlFlagsAsync(
                options.PrimaryNodeId,
                snap.DeploymentsPaused,
                snap.PauseReason,
                snap.PausedAtUtc,
                snap.PausedBySid,
                null,
                null,
                null,
                nowUtc,
                cancellationToken);
        }

        if (updatedState.PeerCacheKillSwitch && !peerCacheControlState.KillSwitchActive)
        {
            peerCacheControlState.Update(
                true,
                updatedState.PeerCacheKillReason,
                actor.UserSid,
                updatedState.PeerCacheKillUpdatedUtc ?? nowUtc);
        }

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                "cluster.resync_required",
                Guid.Empty,
                updatedState.FencingEpoch,
                null,
                null,
                nowUtc),
            cancellationToken);

        sw.Stop();
        var durationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 4);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "HaPrimaryPromoted",
                "HighAvailability",
                updatedState.PrimaryNodeId,
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    previousPrimary = currentState.PrimaryNodeId,
                    newPrimary = updatedState.PrimaryNodeId,
                    newEpoch = updatedState.FencingEpoch,
                    invalidatedDeploymentLeases,
                    revokedPeerGrants,
                    fencingEvidence = request.OldPrimaryFencedEvidence.Trim(),
                    reason = request.Reason.Trim()
                })),
            cancellationToken);

        return Results.Ok(new PromotePrimaryResponse(
            Promoted: true,
            ClusterState: updatedState.ClusterState,
            NewPrimaryNodeId: updatedState.PrimaryNodeId,
            NewFencingEpoch: updatedState.FencingEpoch,
            InvalidatedDeploymentLeases: invalidatedDeploymentLeases,
            RevokedPeerCacheGrants: revokedPeerGrants,
            EmergencyStopRechecked: true,
            ResyncHintEmitted: true,
            MeasuredFailoverDurationSeconds: durationSeconds,
            Message: $"Promoted '{updatedState.PrimaryNodeId}' at epoch {updatedState.FencingEpoch}; {invalidatedDeploymentLeases} deployment lease(s) and {revokedPeerGrants} peer grant(s) invalidated.",
            PromotedAtUtc: nowUtc));
    }

    private static async Task<IResult> FailbackRejoin(
        FailbackRejoinRequest? request,
        HttpContext context,
        IHighAvailabilityRepository haRepository,
        IOptions<HighAvailabilityOptions> haOptionsAccessor,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageHighAvailability(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only global Administrators may authorize standby failback/rejoin.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("RejoiningNodeId, VerificationEvidence, and Reason are required.");
        }

        var options = haOptionsAccessor.Value;
        var nowUtc = timeProvider.GetUtcNow();
        var state = await haRepository.GetFencingStateAsync(options.PrimaryNodeId, nowUtc, cancellationToken);

        var gate = ClusterFailoverStateMachine.ValidateFailbackRejoin(
            request.RejoiningNodeId,
            state.PrimaryNodeId,
            request.ExpectedFencingEpoch,
            state.FencingEpoch,
            request.RewindOrBasebackupVerified,
            request.VerificationEvidence);

        if (!gate.Allowed)
        {
            return HiveApiEndpoints.Problem(gate.SuggestedHttpStatusCode, gate.ReasonCode, gate.Message);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "HaStandbyRejoined",
                "HighAvailability",
                request.RejoiningNodeId.Trim(),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    epoch = state.FencingEpoch,
                    evidence = request.VerificationEvidence.Trim(),
                    reason = request.Reason.Trim()
                })),
            cancellationToken);

        return Results.Ok(new FailbackRejoinResponse(
            Accepted: true,
            RejoiningNodeId: request.RejoiningNodeId.Trim(),
            AssignedRole: nameof(ClusterNodeRole.StandbyReadOnly),
            CurrentFencingEpoch: state.FencingEpoch,
            Message: $"Node '{request.RejoiningNodeId.Trim()}' verified for clean StandbyReadOnly rejoin at epoch {state.FencingEpoch}.",
            CompletedAtUtc: nowUtc));
    }

    private static async Task<IResult> GetResyncCursor(
        IHighAvailabilityRepository haRepository,
        IOutboxRepository outboxRepository,
        DeploymentControlState deploymentControlState,
        PeerCacheControlState peerCacheControlState,
        IOptions<HighAvailabilityOptions> haOptionsAccessor,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var options = haOptionsAccessor.Value;
        var nowUtc = timeProvider.GetUtcNow();
        var state = await haRepository.GetFencingStateAsync(options.PrimaryNodeId, nowUtc, cancellationToken);
        var pendingOutbox = await outboxRepository.CountPendingAsync(cancellationToken);

        return Results.Ok(new ClusterResyncCursorDto(
            FencingEpoch: state.FencingEpoch,
            PrimaryNodeId: state.PrimaryNodeId,
            PendingOutboxCount: pendingOutbox,
            DeploymentsPaused: deploymentControlState.DeploymentsPaused || state.DeploymentsPaused,
            PeerCacheKillSwitchActive: peerCacheControlState.KillSwitchActive || state.PeerCacheKillSwitch,
            PollingFallbackRecommended: options.Enabled,
            LastFailoverUtc: state.LastFailoverUtc,
            ServerUtc: nowUtc));
    }

    private static async Task<IResult> RecordDrill(
        RecordRpoRtoDrillRequest? request,
        HttpContext context,
        IHighAvailabilityRepository haRepository,
        IOptions<HighAvailabilityOptions> haOptionsAccessor,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageHighAvailability(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only global Administrators may record HA failover/PITR drills.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.DrillType))
        {
            return HiveApiEndpoints.ValidationProblem("DrillType is required.");
        }

        var thresholds = haOptionsAccessor.Value.ToThresholds();
        var (meetsRpo, meetsRto) = RpoRtoEvaluator.Evaluate(
            request.MeasuredRpoSeconds,
            request.MeasuredRtoSeconds,
            thresholds);

        var nowUtc = timeProvider.GetUtcNow();
        var record = new RpoRtoDrillRecordDto(
            DrillId: Guid.NewGuid(),
            DrillType: request.DrillType.Trim(),
            MeasuredRpoSeconds: Math.Max(0, request.MeasuredRpoSeconds),
            MeasuredRtoSeconds: Math.Max(0, request.MeasuredRtoSeconds),
            TargetRpoSeconds: thresholds.RpoTargetHours * 3600.0,
            TargetRtoSeconds: thresholds.RtoTargetHours * 3600.0,
            MeetsRpo: meetsRpo,
            MeetsRto: meetsRto,
            ArtifactVerified: request.ArtifactVerified,
            EscrowKeyVersionVerified: request.EscrowKeyVersionVerified,
            NoDuplicatePrivilegedEffects: request.NoDuplicatePrivilegedEffects,
            ConductedBySid: actor.UserSid,
            Notes: (request.Notes ?? string.Empty).Trim(),
            RecordedAtUtc: nowUtc);

        await haRepository.RecordDrillAsync(record, cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "HaDrillRecorded",
                "HighAvailability",
                record.DrillId.ToString("D"),
                meetsRpo && meetsRto && record.ArtifactVerified && record.EscrowKeyVersionVerified ? "Success" : "Failed",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    drillType = record.DrillType,
                    measuredRpoSeconds = record.MeasuredRpoSeconds,
                    measuredRtoSeconds = record.MeasuredRtoSeconds,
                    meetsRpo,
                    meetsRto
                })),
            cancellationToken);

        return Results.Ok(record);
    }

    private static async Task<IResult> ListDrills(
        int? limit,
        HttpContext context,
        IHighAvailabilityRepository haRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewHighAvailability(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view HA drill records.");
        }

        var drills = await haRepository.ListDrillsAsync(limit ?? 50, cancellationToken);
        return Results.Ok(drills);
    }
}
