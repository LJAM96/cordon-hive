using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Devices;
using Hive.Domain.Identity;
using Hive.Domain.Resilience;
using Hive.Domain.Software;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Hive.Server.Services;

namespace Hive.Server.Endpoints;

public static class ResilienceEndpoints
{
    private const int MaxReasonLength = 512;
    private const int MaxBatchEvents = 200;

    public static RouteGroupBuilder MapResilienceEndpoints(this RouteGroupBuilder api)
    {
        // E11 — Offline Resilience & Capacity
        api.MapPost("/agent/reconnect-negotiate", NegotiateReconnect)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/agent/resilient-events", IngestResilientEvents)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/resilience/intents/validate", ValidateUserIntents)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/operations/capacity", GetCapacitySnapshot)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        // E12 — Optional Centrally Authorized Peer/Site Package Cache
        api.MapGet("/peer-cache/status", GetPeerCacheStatus)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/peer-cache/hosts", ListCacheHosts)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/peer-cache/hosts/approve", ApproveCacheHost)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/peer-cache/hosts/{deviceId:guid}/withdraw", WithdrawCacheHost)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/peer-cache/kill-switch", UpdateKillSwitch)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/peer-cache/events", ListTransferEvents)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/agent/cache-advertisements", AdvertiseCachePackage)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/agent/package-transfer-grants", RequestTransferGrant)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/agent/package-transfer-grants/validate", ValidateTransferGrant)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/agent/package-transfer-events", RecordTransferEvent)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        return api;
    }

    private static async Task<IResult> NegotiateReconnect(
        ReconnectNegotiationRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ReconnectStormController stormController,
        DeploymentControlState deploymentControlState,
        PeerCacheControlState peerCacheControlState,
        TransferGrantSigningService grantSigningService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (device is null || device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.ForbiddenProblem("Device certificate is unknown or revoked.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.AgentVersion))
        {
            return HiveApiEndpoints.ValidationProblem("AgentVersion and QueueHealth are required.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (!stormController.TryAcquire(deviceId, nowUtc, out var retryAfterSeconds, out _))
        {
            context.Response.Headers.RetryAfter = retryAfterSeconds.ToString();
            return Results.Problem(
                title: "Reconnect throttled",
                detail: "Fleet or per-device reconnect quota exceeded; retry with jittered exponential backoff.",
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        var compatible = request.ProtocolVersion == ProtocolConstants.ProtocolVersion;
        var peerEnabled = grantSigningService.IsEnabled && !peerCacheControlState.KillSwitchActive;
        var requiresReset = request.LocalPolicyRevision > device.PolicyRevision;
        var invalidatedReasons = new List<string>();
        if (deploymentControlState.DeploymentsPaused)
        {
            invalidatedReasons.Add("deployments_paused_emergency_stop");
        }

        return Results.Ok(new ReconnectNegotiationResponse(
            Compatible: compatible,
            ServerProtocolVersion: ProtocolConstants.ProtocolVersion,
            CurrentPolicyRevision: device.PolicyRevision,
            DeploymentsPaused: deploymentControlState.DeploymentsPaused,
            PeerCacheEnabled: peerEnabled,
            MaxBatchSize: MaxBatchEvents,
            SuggestedDelaySeconds: 0,
            RequiresSnapshotReset: requiresReset,
            ServerUtc: nowUtc,
            InvalidatedLeaseReasons: invalidatedReasons));
    }

    private static async Task<IResult> IngestResilientEvents(
        IngestResilientEventsRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IResilienceRepository resilienceRepository,
        ReconnectStormController stormController,
        DeploymentControlState deploymentControlState,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (device is null || device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.ForbiddenProblem("Device certificate is unknown or revoked.");
        }

        if (request is null || request.Events is null)
        {
            return HiveApiEndpoints.ValidationProblem("Events array is required.");
        }

        if (request.Events.Count > MaxBatchEvents)
        {
            return HiveApiEndpoints.ValidationProblem($"Batch cannot exceed {MaxBatchEvents} events.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (!stormController.TryAcquire(deviceId, nowUtc, out var retryAfterSeconds, out _))
        {
            context.Response.Headers.RetryAfter = retryAfterSeconds.ToString();
            return Results.Problem(
                title: "Reconnect batch throttled",
                detail: "Reconnect drain rate exceeded; back off before next batch.",
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        var validEvents = new List<ResilientEventEnvelopeDto>(request.Events.Count);
        var rejections = new List<ResilientEventRejectionDto>();

        foreach (var ev in request.Events)
        {
            var check = ResilientEventValidator.Validate(ev, deviceId);
            if (check.Valid)
            {
                validEvents.Add(ev);
            }
            else
            {
                rejections.Add(new ResilientEventRejectionDto(ev.EventId, check.ReasonCode, check.Message));
            }
        }

        var ingestResult = await resilienceRepository.IngestEventsAsync(
            deviceId,
            validEvents,
            request.QueueHealth,
            nowUtc,
            cancellationToken);

        return Results.Ok(new IngestResilientEventsResponse(
            AcceptedCount: ingestResult.AcceptedCount,
            DuplicateCount: ingestResult.DuplicateCount,
            RejectedCount: rejections.Count,
            AcknowledgedEventIds: ingestResult.AcknowledgedEventIds,
            Rejections: rejections,
            ServerUtc: nowUtc,
            PolicyRevision: device.PolicyRevision,
            DeploymentsPaused: deploymentControlState.DeploymentsPaused));
    }

    private static async Task<IResult> ValidateUserIntents(
        ValidateUserIntentsRequest? request,
        HttpContext context,
        IUserAccountRepository userAccountRepository,
        INotificationRepository notificationRepository,
        ISupportRepository supportRepository,
        ILaboratoryMapRepository laboratoryMapRepository,
        IAssetRepository assetRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice)
        {
            return HiveApiEndpoints.ForbiddenProblem("User authentication is required.");
        }

        if (request is null || request.Intents is null)
        {
            return HiveApiEndpoints.ValidationProblem("Intents list is required.");
        }

        if (request.Intents.Count > 100)
        {
            return HiveApiEndpoints.ValidationProblem("Cannot validate more than 100 intents per request.");
        }

        var userActive = true;
        if (Guid.TryParse(actor.UserSid, out var userId))
        {
            var userAccount = await userAccountRepository.GetByIdAsync(userId, cancellationToken);
            userActive = userAccount is not null && userAccount.IsActive;
        }

        var eligibleIds = new List<string>();
        var conflicts = new List<UserIntentConflictDto>();

        foreach (var intent in request.Intents)
        {
            var (hasPermission, currentVersion) = await ResolveIntentTargetAsync(
                actor,
                intent,
                notificationRepository,
                supportRepository,
                laboratoryMapRepository,
                assetRepository,
                cancellationToken);

            var eval = UserIntentReconciler.Evaluate(
                intent,
                actor.UserSid,
                userActive,
                hasPermission,
                currentVersion);

            if (eval.Eligible)
            {
                eligibleIds.Add(intent.IntentId);
            }
            else if (eval.Conflict is not null)
            {
                conflicts.Add(eval.Conflict);
            }
        }

        return Results.Ok(new ValidateUserIntentsResponse(
            eligibleIds,
            conflicts,
            timeProvider.GetUtcNow()));
    }

    private static async Task<(bool HasPermission, long? CurrentVersion)> ResolveIntentTargetAsync(
        ActorIdentity actor,
        UserIntentSubmissionDto intent,
        INotificationRepository notificationRepository,
        ISupportRepository supportRepository,
        ILaboratoryMapRepository laboratoryMapRepository,
        IAssetRepository assetRepository,
        CancellationToken cancellationToken)
    {
        var kind = (intent.ResourceType ?? string.Empty).Trim().ToLowerInvariant();
        switch (kind)
        {
            case "notification":
            {
                var notification = await notificationRepository.GetNotificationAsync(intent.ResourceId, cancellationToken);
                return (actor.Roles.Count > 0, notification?.Revision);
            }
            case "support_ticket":
            {
                var ticket = await supportRepository.GetTicketAsync(intent.ResourceId, cancellationToken);
                if (ticket is null)
                {
                    return (actor.Roles.Count > 0, null);
                }

                var canAccess = ScopeAuthorizationService.CanViewTicket(actor, ticket.SiteId, ticket.ReporterUserSid);
                return (canAccess, ticket.RowVersion);
            }
            case "floor_plan":
            {
                var plan = await laboratoryMapRepository.GetFloorPlanSummaryAsync(intent.ResourceId, cancellationToken);
                if (plan is null)
                {
                    return (actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor), null);
                }

                var canEdit = ScopeAuthorizationService.CanEditLaboratoryMap(actor, plan.SiteId);
                return (canEdit, plan.RowVersion);
            }
            case "asset":
            {
                var asset = await assetRepository.GetAssetDetailAsync(intent.ResourceId, cancellationToken);
                if (asset is null)
                {
                    return (actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor), null);
                }

                var canManage = ScopeAuthorizationService.CanManageAssets(actor, asset.SiteId);
                return (canManage, asset.RowVersion);
            }
            default:
                return (false, null);
        }
    }

    private static async Task<IResult> GetCapacitySnapshot(
        HttpContext context,
        IConfiguration configuration,
        IDeviceRepository deviceRepository,
        IResilienceRepository resilienceRepository,
        IOutboxRepository outboxRepository,
        IDeploymentRepository deploymentRepository,
        TelemetryRetentionHostedService retentionService,
        ReconnectStormController stormController,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewOperationalHealth(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view operational capacity metrics.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var storageProvider = configuration["Storage:Provider"] ?? "InMemory";
        var devices = await deviceRepository.ListAsync(
            siteId: null,
            allowedSiteIds: actor.AllowedSiteIds,
            allSites: actor.AllSitesAccess,
            assignedUserSid: null,
            cancellationToken: cancellationToken);

        var onlineCount = 0;
        var staleCount = 0;
        foreach (var d in devices)
        {
            var connState = DeviceConnectivityEvaluator.Evaluate(d.LastSeenUtc, nowUtc);
            if (connState == ConnectivityState.Online)
            {
                onlineCount++;
            }
            else
            {
                staleCount++;
            }
        }

        var queueHealthMap = await resilienceRepository.ListDeviceQueueHealthAsync(cancellationToken);
        var visibleHealth = devices
            .Where(d => queueHealthMap.ContainsKey(d.DeviceId))
            .Select(d => queueHealthMap[d.DeviceId])
            .ToArray();

        var degradedCount = visibleHealth.Count(q => q.CriticalPersistenceDegraded);
        var pendingQueueSum = visibleHealth.Sum(q => (long)q.TotalPendingCount);
        var droppedRoutineSum = visibleHealth.Sum(q => q.DroppedRoutineCount);
        var pendingOutbox = await outboxRepository.CountPendingAsync(cancellationToken);
        var dedupTotal = await resilienceRepository.GetDeduplicatedEventsTotalAsync(cancellationToken);
        var activeLeases = await deploymentRepository.CountActiveLeasesAsync(nowUtc, cancellationToken);

        return Results.Ok(new CapacitySnapshotDto(
            CapturedAtUtc: nowUtc,
            StorageProvider: storageProvider,
            TotalDevices: devices.Count,
            OnlineDevices: onlineCount,
            StaleOrOfflineDevices: staleCount,
            DevicesWithDegradedQueues: degradedCount,
            TotalReportedPendingQueueItems: pendingQueueSum,
            TotalReportedDroppedRoutineItems: droppedRoutineSum,
            PendingOutboxEvents: pendingOutbox,
            DeduplicatedEventsTotal: dedupTotal,
            ActiveDeploymentLeases: activeLeases,
            ReconnectThrottleLimitPerMinute: stormController.MaxPerMinuteFleet,
            CurrentReconnectWindowCount: stormController.GetCurrentFleetWindowCount(nowUtc),
            EstimatedDailySamplesAt10s: CapacityProjectionCalculator.EstimateDailyLogicalSamples(devices.Count),
            LastTelemetryPruneUtc: retentionService.LastPruneUtc));
    }

    private static async Task<IResult> GetPeerCacheStatus(
        HttpContext context,
        IPeerCacheRepository peerCacheRepository,
        PeerCacheControlState controlState,
        TransferGrantSigningService signingService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewOperationalHealth(actor) &&
            !actor.HasAnyRole(HiveRole.SoftwareAdmin))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view peer package cache status.");
        }

        var control = controlState.GetSnapshot();
        var status = await peerCacheRepository.GetStatusAsync(
            signingService.IsEnabled,
            control.KillSwitchActive,
            control.KillSwitchReason,
            control.KillSwitchUpdatedUtc,
            timeProvider.GetUtcNow(),
            cancellationToken);

        return Results.Ok(status);
    }

    private static async Task<IResult> ListCacheHosts(
        string? siteId,
        HttpContext context,
        IPeerCacheRepository peerCacheRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        var trimmedSite = string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim();
        if (trimmedSite is not null)
        {
            if (!ScopeAuthorizationService.CanViewPeerCache(actor, trimmedSite))
            {
                return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view peer cache hosts for this site.");
            }
        }
        else if (!actor.HasAnyRole(HiveRole.Administrator, HiveRole.SoftwareAdmin, HiveRole.Supervisor, HiveRole.Auditor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to list peer cache hosts.");
        }

        var hosts = await peerCacheRepository.ListHostsAsync(
            trimmedSite,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);
        return Results.Ok(hosts);
    }

    private static async Task<IResult> ApproveCacheHost(
        ApproveCacheHostRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IPeerCacheRepository peerCacheRepository,
        IAuditRepository auditRepository,
        IOutboxRepository outboxRepository,
        TransferGrantSigningService signingService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (request is null || request.DeviceId == Guid.Empty)
        {
            return HiveApiEndpoints.ValidationProblem("DeviceId is required.");
        }

        var device = await deviceRepository.GetByIdAsync(request.DeviceId, cancellationToken);
        if (device is null || device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.ValidationProblem("Target workstation must exist and have Active enrollment.");
        }

        if (!ScopeAuthorizationService.CanManagePeerCache(actor, device.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only site Administrators may approve peer cache hosts.");
        }

        if (!signingService.IsEnabled)
        {
            return HiveApiEndpoints.ValidationProblem("Optional peer package cache (PeerCache:Enabled) is disabled in server configuration.");
        }

        if (!PeerCacheNetworkValidator.TryValidateSecurityZone(request.SecurityZone, out var normalizedZone, out var zoneReason))
        {
            return HiveApiEndpoints.ValidationProblem($"Invalid SecurityZone ({zoneReason}). Evidence/isolated zones are forbidden.");
        }

        if (!PeerCacheNetworkValidator.TryValidateCacheEndpointUri(request.EndpointUri, out var normalizedUri, out var uriReason))
        {
            return HiveApiEndpoints.ValidationProblem($"Invalid EndpointUri ({uriReason}). Private LAN HTTPS without query/userinfo is required.");
        }

        if (string.IsNullOrWhiteSpace(request.ListenInterface) ||
            request.MaxCacheBytes <= 0 ||
            request.MaxBandwidthMbps <= 0 ||
            string.IsNullOrWhiteSpace(request.RedistributionLicenceRef))
        {
            return HiveApiEndpoints.ValidationProblem("ListenInterface, positive MaxCacheBytes/MaxBandwidthMbps, and RedistributionLicenceRef are required.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var host = new CacheHostDto(
            DeviceId: device.DeviceId,
            Hostname: device.Hostname,
            SiteId: device.SiteId,
            SecurityZone: normalizedZone,
            EndpointUri: normalizedUri,
            ListenInterface: request.ListenInterface.Trim(),
            MaxCacheBytes: request.MaxCacheBytes,
            MaxBandwidthMbps: request.MaxBandwidthMbps,
            RedistributionLicenceRef: request.RedistributionLicenceRef.Trim(),
            ApprovedByUserSid: actor.UserSid,
            ApprovedAtUtc: nowUtc,
            Status: "Active",
            IsQuarantined: false,
            QuarantineReason: null,
            QuarantinedAtUtc: null,
            UpdatedAtUtc: nowUtc);

        var saved = await peerCacheRepository.ApproveHostAsync(host, cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "PeerCacheHostApproved",
                "PeerCacheHost",
                device.DeviceId.ToString("D"),
                "Success",
                device.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    securityZone = saved.SecurityZone,
                    endpointUri = saved.EndpointUri,
                    maxCacheBytes = saved.MaxCacheBytes,
                    maxBandwidthMbps = saved.MaxBandwidthMbps,
                    redistributionLicenceRef = saved.RedistributionLicenceRef
                })),
            cancellationToken);

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(Guid.NewGuid(), "peer-cache.changed", device.DeviceId, nowUtc.ToUnixTimeMilliseconds(), device.SiteId, null, nowUtc),
            cancellationToken);

        return Results.Ok(saved);
    }

    private static async Task<IResult> WithdrawCacheHost(
        Guid deviceId,
        WithdrawCacheHostRequest? request,
        HttpContext context,
        IPeerCacheRepository peerCacheRepository,
        IAuditRepository auditRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        var existing = await peerCacheRepository.GetHostAsync(deviceId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Not Found", "Cache host not found.");
        }

        if (!ScopeAuthorizationService.CanManagePeerCache(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only site Administrators may withdraw peer cache hosts.");
        }

        var reason = string.IsNullOrWhiteSpace(request?.Reason) ? "Withdrawn by administrator." : request.Reason.Trim();
        if (reason.Length > MaxReasonLength)
        {
            return HiveApiEndpoints.ValidationProblem("Reason exceeds maximum length.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var (updated, revokedGrants) = await peerCacheRepository.WithdrawHostAsync(deviceId, reason, nowUtc, cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "PeerCacheHostWithdrawn",
                "PeerCacheHost",
                deviceId.ToString("D"),
                "Success",
                existing.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new { reason, revokedGrants })),
            cancellationToken);

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(Guid.NewGuid(), "peer-cache.changed", deviceId, nowUtc.ToUnixTimeMilliseconds(), existing.SiteId, null, nowUtc),
            cancellationToken);

        return Results.Ok(new { host = updated, revokedGrants });
    }

    private static async Task<IResult> UpdateKillSwitch(
        PeerCacheKillSwitchRequest? request,
        HttpContext context,
        PeerCacheControlState controlState,
        IPeerCacheRepository peerCacheRepository,
        IHighAvailabilityRepository haRepository,
        Microsoft.Extensions.Options.IOptions<HighAvailabilityOptions> haOptionsAccessor,
        IAuditRepository auditRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanOperateEmergencyStop(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Only Administrators may operate the peer cache kill switch.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Reason is required.");
        }

        var reason = request.Reason.Trim();
        if (reason.Length > MaxReasonLength)
        {
            return HiveApiEndpoints.ValidationProblem("Reason exceeds maximum length.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        controlState.Update(request.EnableKillSwitch, reason, actor.UserSid, nowUtc);
        await haRepository.SaveControlFlagsAsync(
            haOptionsAccessor.Value.PrimaryNodeId,
            null,
            null,
            null,
            null,
            request.EnableKillSwitch,
            reason,
            nowUtc,
            nowUtc,
            cancellationToken);

        var revokedCount = 0;
        if (request.EnableKillSwitch && request.RevokeActiveGrants)
        {
            revokedCount = await peerCacheRepository.RevokeAllActiveGrantsAsync("peer_cache_kill_switch", nowUtc, cancellationToken);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "PeerCacheKillSwitchUpdated",
                "PeerCache",
                "global",
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new { request.EnableKillSwitch, request.RevokeActiveGrants, revokedCount, reason })),
            cancellationToken);

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(Guid.NewGuid(), "peer-cache.changed", Guid.Empty, nowUtc.ToUnixTimeMilliseconds(), null, null, nowUtc),
            cancellationToken);

        return Results.Ok(new PeerCacheKillSwitchResponse(
            request.EnableKillSwitch,
            revokedCount,
            reason,
            nowUtc));
    }

    private static async Task<IResult> ListTransferEvents(
        string? siteId,
        int? limit,
        HttpContext context,
        IPeerCacheRepository peerCacheRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        var trimmedSite = string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim();
        if (trimmedSite is not null)
        {
            if (!ScopeAuthorizationService.CanViewPeerCache(actor, trimmedSite))
            {
                return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view peer cache events for this site.");
            }
        }
        else if (!actor.HasAnyRole(HiveRole.Administrator, HiveRole.SoftwareAdmin, HiveRole.Supervisor, HiveRole.Auditor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view peer cache events.");
        }

        var events = await peerCacheRepository.ListTransferEventsAsync(
            trimmedSite,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            limit ?? 100,
            cancellationToken);
        return Results.Ok(events);
    }

    private static async Task<IResult> AdvertiseCachePackage(
        AdvertiseCachePackageRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IDeploymentRepository deploymentRepository,
        IPeerCacheRepository peerCacheRepository,
        PeerCacheControlState controlState,
        TransferGrantSigningService signingService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        if (!signingService.IsEnabled || controlState.KillSwitchActive)
        {
            return HiveApiEndpoints.ForbiddenProblem("Peer package cache is disabled or kill switch is active.");
        }

        var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (device is null || device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.ForbiddenProblem("Device is not active.");
        }

        var cacheHost = await peerCacheRepository.GetHostAsync(deviceId, cancellationToken);
        if (cacheHost is null || cacheHost.IsQuarantined || !string.Equals(cacheHost.Status, "Active", StringComparison.OrdinalIgnoreCase))
        {
            return HiveApiEndpoints.ForbiddenProblem("Device is not an active, non-quarantined approved cache host.");
        }

        if (request is null || request.PackageId == Guid.Empty || !PeerCacheNetworkValidator.IsValidSha256Hex(request.PackageSha256))
        {
            return HiveApiEndpoints.ValidationProblem("PackageId and valid 64-hex PackageSha256 are required.");
        }

        var package = await deploymentRepository.GetPackageByIdAsync(request.PackageId, cancellationToken);
        var normalizedSha = PeerCacheNetworkValidator.NormalizeSha256Hex(request.PackageSha256);
        if (package is null ||
            !string.Equals(package.Sha256, normalizedSha, StringComparison.OrdinalIgnoreCase) ||
            request.VerifiedBytes != package.SizeBytes)
        {
            return HiveApiEndpoints.ValidationProblem("Advertised package digest and verified byte count must match an authoritative central package.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var ttl = Math.Clamp(request.TtlMinutes, 5, signingService.MaxAdvertisementTtlMinutes);

        var ad = new CacheAdvertisementDto(
            AdvertisementId: Guid.NewGuid(),
            SourceDeviceId: device.DeviceId,
            SiteId: device.SiteId,
            PackageId: package.Id,
            PackageSha256: normalizedSha,
            VerifiedBytes: package.SizeBytes,
            ChunkSizeBytes: request.ChunkSizeBytes,
            AdvertisedAtUtc: nowUtc,
            ExpiresAtUtc: nowUtc.AddMinutes(ttl),
            IsActive: true);

        var saved = await peerCacheRepository.UpsertAdvertisementAsync(ad, cancellationToken);
        return Results.Ok(saved);
    }

    private static async Task<IResult> RequestTransferGrant(
        RequestTransferGrantRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        IDeploymentRepository deploymentRepository,
        IPeerCacheRepository peerCacheRepository,
        DeploymentControlState deploymentControlState,
        PeerCacheControlState peerCacheControlState,
        TransferGrantSigningService signingService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid receiverId || !ScopeAuthorizationService.CanSendHeartbeat(actor, receiverId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        if (request is null || request.PackageId == Guid.Empty || !PeerCacheNetworkValidator.IsValidSha256Hex(request.ExpectedSha256))
        {
            return HiveApiEndpoints.ValidationProblem("PackageId and valid 64-hex ExpectedSha256 are required.");
        }

        var normalizedSha = PeerCacheNetworkValidator.NormalizeSha256Hex(request.ExpectedSha256);
        var fallbackPath = $"{ProtocolConstants.ApiPrefix}/packages/{request.PackageId:D}/content";
        var nowUtc = timeProvider.GetUtcNow();

        var receiver = await deviceRepository.GetByIdAsync(receiverId, cancellationToken);
        var receiverActive = receiver is not null && receiver.EnrollmentState == EnrollmentState.Active;
        var package = await deploymentRepository.GetPackageByIdAsync(request.PackageId, cancellationToken);
        var releases = await softwareRepository.ListReleasesAsync(cancellationToken: cancellationToken);
        var approvedAndSigned = package is not null &&
                                string.Equals(package.Sha256, normalizedSha, StringComparison.OrdinalIgnoreCase) &&
                                releases.Any(r =>
                                    r.ApprovalState == ReleaseApprovalState.Approved &&
                                    string.Equals(r.PackageSha256, normalizedSha, StringComparison.OrdinalIgnoreCase));

        CacheHostDto? selectedHost = null;
        CacheAdvertisementDto? selectedAd = null;
        var sourceActive = false;
        var sourceProtected = false;
        var sourceFresh = false;
        PeerTransferEligibilityDecision? lastDenial = null;

        if (receiver is not null)
        {
            var ads = await peerCacheRepository.FindActiveAdvertisementsAsync(
                receiver.SiteId,
                request.PackageId,
                normalizedSha,
                nowUtc,
                cancellationToken);

            foreach (var ad in ads)
            {
                var candidateHost = await peerCacheRepository.GetHostAsync(ad.SourceDeviceId, cancellationToken);
                var candidateDevice = await deviceRepository.GetByIdAsync(ad.SourceDeviceId, cancellationToken);
                var candActive = candidateDevice is not null && candidateDevice.EnrollmentState == EnrollmentState.Active;
                var candProtected = candidateDevice?.ProtectedModeActive ?? true;
                var candFresh = candidateDevice is not null &&
                                DeviceConnectivityEvaluator.Evaluate(candidateDevice.LastSeenUtc, nowUtc) == ConnectivityState.Online;

                var decision = PeerTransferPolicyEvaluator.EvaluateGrantRequest(
                    signingService.IsEnabled,
                    peerCacheControlState.KillSwitchActive,
                    deploymentControlState.DeploymentsPaused,
                    request.IsMeteredConnection,
                    receiverActive,
                    approvedAndSigned,
                    receiverId,
                    receiver.SiteId,
                    request.ReceiverSecurityZone,
                    candidateHost,
                    candActive,
                    candProtected,
                    candFresh,
                    ad,
                    request.PackageId,
                    normalizedSha,
                    nowUtc);

                if (decision.Eligible)
                {
                    selectedHost = candidateHost;
                    selectedAd = ad;
                    sourceActive = candActive;
                    sourceProtected = candProtected;
                    sourceFresh = candFresh;
                    break;
                }

                lastDenial = decision;
            }
        }

        if (selectedHost is null || selectedAd is null)
        {
            var fallbackDecision = lastDenial ?? PeerTransferPolicyEvaluator.EvaluateGrantRequest(
                signingService.IsEnabled,
                peerCacheControlState.KillSwitchActive,
                deploymentControlState.DeploymentsPaused,
                request.IsMeteredConnection,
                receiverActive,
                approvedAndSigned,
                receiverId,
                receiver?.SiteId ?? string.Empty,
                request.ReceiverSecurityZone,
                candidateSourceHost: null,
                sourceDeviceActive: sourceActive,
                sourceProtectedModeActive: sourceProtected,
                sourceHeartbeatFresh: sourceFresh,
                advertisement: null,
                request.PackageId,
                normalizedSha,
                nowUtc);

            return Results.Ok(new TransferGrantIssuanceResponse(
                PeerEligible: false,
                ReasonCode: fallbackDecision.ReasonCode,
                Grant: null,
                CentralFallbackPath: fallbackPath,
                Message: fallbackDecision.Message));
        }

        var sourceDevice = (await deviceRepository.GetByIdAsync(selectedHost.DeviceId, cancellationToken))!;
        var grant = signingService.SignGrant(
            sourceDeviceId: selectedHost.DeviceId,
            sourceEndpointUri: selectedHost.EndpointUri,
            sourceCertificateThumbprint: sourceDevice.CertificateThumbprint,
            receiverDeviceId: receiverId,
            siteId: receiver!.SiteId,
            securityZone: selectedHost.SecurityZone,
            packageId: package!.Id,
            packageSha256: normalizedSha,
            maxBytes: package.SizeBytes,
            policyRevision: receiver.PolicyRevision,
            issuedAtUtc: nowUtc);

        await peerCacheRepository.CreateGrantAsync(grant, cancellationToken);

        return Results.Ok(new TransferGrantIssuanceResponse(
            PeerEligible: true,
            ReasonCode: "peer_grant_issued",
            Grant: grant,
            CentralFallbackPath: fallbackPath,
            Message: "Signed peer transfer grant issued; verify whole-file SHA-256 and signed manifest independently."));
    }

    private static async Task<IResult> ValidateTransferGrant(
        ValidateTransferGrantRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IPeerCacheRepository peerCacheRepository,
        PeerCacheControlState controlState,
        TransferGrantSigningService signingService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid sourceDeviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, sourceDeviceId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        if (request is null || request.GrantId == Guid.Empty)
        {
            return HiveApiEndpoints.ValidationProblem("GrantId is required.");
        }

        if (!signingService.IsEnabled || controlState.KillSwitchActive)
        {
            return Results.Ok(new ValidateTransferGrantResponse(false, "peer_cache_disabled_or_killed", 0, null));
        }

        var (grant, isRevoked, revokedReason) = await peerCacheRepository.GetGrantAsync(request.GrantId, cancellationToken);
        if (grant is null)
        {
            return Results.Ok(new ValidateTransferGrantResponse(false, "grant_not_found", 0, null));
        }

        if (isRevoked)
        {
            return Results.Ok(new ValidateTransferGrantResponse(false, revokedReason ?? "grant_revoked", 0, grant.ExpiresAtUtc));
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (grant.ExpiresAtUtc <= nowUtc)
        {
            return Results.Ok(new ValidateTransferGrantResponse(false, "grant_expired", 0, grant.ExpiresAtUtc));
        }

        if (grant.SourceDeviceId != sourceDeviceId ||
            grant.ReceiverDeviceId != request.ReceiverDeviceId ||
            !string.Equals(grant.PackageSha256, request.PackageSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(grant.Nonce, request.Nonce, StringComparison.Ordinal))
        {
            return Results.Ok(new ValidateTransferGrantResponse(false, "grant_binding_mismatch", 0, grant.ExpiresAtUtc));
        }

        var sourceHost = await peerCacheRepository.GetHostAsync(sourceDeviceId, cancellationToken);
        var receiverDevice = await deviceRepository.GetByIdAsync(request.ReceiverDeviceId, cancellationToken);
        if (sourceHost is null || sourceHost.IsQuarantined || !string.Equals(sourceHost.Status, "Active", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Ok(new ValidateTransferGrantResponse(false, "source_ineligible", 0, grant.ExpiresAtUtc));
        }

        if (receiverDevice is null || receiverDevice.EnrollmentState != EnrollmentState.Active)
        {
            return Results.Ok(new ValidateTransferGrantResponse(false, "receiver_revoked_or_inactive", 0, grant.ExpiresAtUtc));
        }

        return Results.Ok(new ValidateTransferGrantResponse(true, "grant_valid", grant.MaxBytes, grant.ExpiresAtUtc));
    }

    private static async Task<IResult> RecordTransferEvent(
        ReportTransferEventRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IPeerCacheRepository peerCacheRepository,
        IAuditRepository auditRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid receiverId || !ScopeAuthorizationService.CanSendHeartbeat(actor, receiverId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        var receiver = await deviceRepository.GetByIdAsync(receiverId, cancellationToken);
        if (receiver is null || receiver.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.ForbiddenProblem("Device is not active.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Outcome) || !PeerCacheNetworkValidator.IsValidSha256Hex(request.PackageSha256))
        {
            return HiveApiEndpoints.ValidationProblem("Outcome and valid PackageSha256 are required.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);
        var transferEvent = new TransferEventDto(
            EventId: Guid.NewGuid(),
            GrantId: request.GrantId,
            SourceDeviceId: request.SourceDeviceId,
            ReceiverDeviceId: receiverId,
            SiteId: receiver.SiteId,
            PackageId: request.PackageId,
            PackageSha256: PeerCacheNetworkValidator.NormalizeSha256Hex(request.PackageSha256),
            BytesTransferred: Math.Max(0L, request.BytesTransferred),
            DurationMs: Math.Max(0L, request.DurationMs),
            UsedCentralFallback: request.UsedCentralFallback,
            Outcome: request.Outcome.Trim(),
            ReasonCode: string.IsNullOrWhiteSpace(request.ReasonCode) ? null : request.ReasonCode.Trim(),
            CorrelationId: correlationId,
            OccurredAtUtc: nowUtc);

        await peerCacheRepository.RecordTransferEventAsync(transferEvent, cancellationToken);

        var isCorrupt = string.Equals(transferEvent.Outcome, "CorruptHash", StringComparison.OrdinalIgnoreCase) ||
                        request.QuarantineSourceSuggested;

        var sourceQuarantined = false;
        if (isCorrupt && request.SourceDeviceId != Guid.Empty)
        {
            var (quarantinedHost, revokedGrants) = await peerCacheRepository.QuarantineHostAsync(
                request.SourceDeviceId,
                $"Auto-quarantined after SHA-256 mismatch reported by receiver {receiverId:D} ({transferEvent.ReasonCode ?? "corrupt_hash"}).",
                nowUtc,
                cancellationToken);

            sourceQuarantined = quarantinedHost is not null;
            if (sourceQuarantined)
            {
                await auditRepository.AppendAsync(
                    AuditEvent.Create(
                        "Device",
                        receiverId.ToString("D"),
                        "PeerCacheHostQuarantined",
                        "PeerCacheHost",
                        request.SourceDeviceId.ToString("D"),
                        "Success",
                        receiver.SiteId,
                        correlationId,
                        nowUtc,
                        JsonSerializer.Serialize(new
                        {
                            grantId = request.GrantId,
                            packageSha256 = transferEvent.PackageSha256,
                            revokedGrants
                        })),
                    cancellationToken);

                await outboxRepository.EnqueueAsync(
                    new OutboxEventRecord(Guid.NewGuid(), "peer-cache.changed", request.SourceDeviceId, nowUtc.ToUnixTimeMilliseconds(), receiver.SiteId, null, nowUtc),
                    cancellationToken);
            }
        }

        return Results.Ok(new { transferEvent, sourceQuarantined });
    }
}
