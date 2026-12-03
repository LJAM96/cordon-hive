using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Devices;
using Hive.Domain.Enrollment;
using Hive.Domain.Identity;
using Hive.Domain.Power;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Hive.Server.Services;

namespace Hive.Server.Endpoints;

public sealed class PowerOptions
{
    public const string SectionName = "Power";

    /// <summary>
    /// Lab deployments: approve each enrolled device's reported wired wake capability (as both a wake target
    /// and a same-subnet relay) without an administrator click. The server still enforces every relay rule:
    /// wired only, RFC 1918 subnet with a matching directed broadcast, same site, online, never an evidence
    /// zone. Wi-Fi capabilities are never auto-approved. A changed MAC or subnet is re-approved automatically.
    /// </summary>
    public bool AutoApproveWakeCapabilities { get; set; }
}

public static class PowerEndpoints
{
    private const int MaxReasonLength = 512;
    private const int MaxMessageLength = 1024;
    private const int MaxBulkTargets = 50;
    private const string AutoApprovalActor = "auto-approval";

    public static RouteGroupBuilder MapPowerEndpoints(this RouteGroupBuilder api)
    {
        api.MapPut("/agent/wake-capability", ReportWakeCapability)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapGet("/workstations/{id:guid}/wake-capability", GetWakeCapability)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/workstations/{id:guid}/wake-capability/approve", ApproveWakeCapability)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/workstations/{id:guid}/wake", CreateWake)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/wake-requests/bulk", CreateBulkWake)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/wake-requests", ListWakeRequests)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/wake-requests/{id:guid}", GetWakeRequest)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/wake-requests/{id:guid}/cancel", CancelWakeRequest)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/agent/wake-permits", GetAgentWakePermits)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/agent/wake/{id:guid}/attempt", ReportWakeAttempt)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        return api;
    }

    private static async Task<IResult> ReportWakeCapability(
        ReportWakeCapabilityRequest? request,
        HttpContext context,
        Microsoft.Extensions.Options.IOptions<PowerOptions> powerOptions,
        IDeviceRepository deviceRepository,
        IPowerRepository powerRepository,
        IAuditRepository auditRepository,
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
            return HiveApiEndpoints.ForbiddenProblem("Device is not active.");
        }

        if (request is null ||
            string.IsNullOrWhiteSpace(request.InterfaceName) ||
            string.IsNullOrWhiteSpace(request.MacAddress) ||
            string.IsNullOrWhiteSpace(request.SubnetCidr) ||
            string.IsNullOrWhiteSpace(request.BroadcastAddress) ||
            string.IsNullOrWhiteSpace(request.SleepCapability) ||
            string.IsNullOrWhiteSpace(request.HibernateCapability) ||
            string.IsNullOrWhiteSpace(request.ShutdownCapability))
        {
            return HiveApiEndpoints.ValidationProblem(
                "InterfaceName, MacAddress, SubnetCidr, BroadcastAddress, SleepCapability, HibernateCapability, and ShutdownCapability are required.");
        }

        if (!WakeNetworkValidator.TryNormalizeMacAddress(request.MacAddress, out var normalizedMac, out _))
        {
            return HiveApiEndpoints.ValidationProblem("MacAddress must be a valid unicast MAC address.");
        }

        if (!WakeNetworkValidator.TryValidatePrivateSubnetAndBroadcast(
                request.SubnetCidr,
                request.BroadcastAddress,
                out var netReason))
        {
            return HiveApiEndpoints.ValidationProblem(
                $"SubnetCidr and BroadcastAddress must describe a valid RFC1918 private subnet and directed broadcast ({netReason}).");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var capability = await powerRepository.UpsertCapabilityAsync(
            device.DeviceId,
            device.SiteId,
            request.InterfaceName,
            normalizedMac,
            request.SubnetCidr,
            request.BroadcastAddress,
            request.SleepCapability,
            request.HibernateCapability,
            request.ShutdownCapability,
            request.IsWiredEthernet,
            nowUtc,
            cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "Device",
                device.DeviceId.ToString("D"),
                "WakeCapabilityReported",
                "WakeCapability",
                device.DeviceId.ToString("D"),
                "Success",
                device.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    macAddress = capability.MacAddress,
                    subnetCidr = capability.SubnetCidr,
                    broadcastAddress = capability.BroadcastAddress,
                    isWiredEthernet = capability.IsWiredEthernet,
                    isApproved = capability.IsApproved
                })),
            cancellationToken);

        if (powerOptions.Value.AutoApproveWakeCapabilities && capability.IsWiredEthernet && !capability.IsApproved)
        {
            capability = await powerRepository.ApproveCapabilityAsync(
                device.DeviceId,
                device.SiteId,
                capability.MacAddress,
                capability.SubnetCidr,
                capability.BroadcastAddress,
                isApprovedRelay: true,
                relayZoneTag: null,
                AutoApprovalActor,
                nowUtc,
                cancellationToken);

            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "System",
                    AutoApprovalActor,
                    "WakeCapabilityApproved",
                    "WakeCapability",
                    device.DeviceId.ToString("D"),
                    "Success",
                    device.SiteId,
                    CorrelationIdMiddleware.GetCorrelationId(context),
                    nowUtc,
                    JsonSerializer.Serialize(new
                    {
                        macAddress = capability.MacAddress,
                        subnetCidr = capability.SubnetCidr,
                        broadcastAddress = capability.BroadcastAddress,
                        isApprovedRelay = capability.IsApprovedRelay,
                        automatic = true
                    })),
                cancellationToken);
        }

        return Results.Ok(capability);
    }

    private static async Task<IResult> GetWakeCapability(
        Guid id,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IPowerRepository powerRepository,
        CancellationToken cancellationToken)
    {
        var device = await deviceRepository.GetByIdAsync(id, cancellationToken);
        if (device is null)
        {
            return WorkstationNotFound(id);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewWorkstation(actor, device.SiteId, device.AssignedUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view this workstation.");
        }

        var capability = await powerRepository.GetCapabilityAsync(id, cancellationToken);
        if (capability is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Wake capability not found",
                $"Workstation '{id:D}' has not reported or been assigned a Wake-on-LAN capability.");
        }

        return Results.Ok(capability);
    }

    private static async Task<IResult> ApproveWakeCapability(
        Guid id,
        ApproveWakeCapabilityRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IPowerRepository powerRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var device = await deviceRepository.GetByIdAsync(id, cancellationToken);
        if (device is null)
        {
            return WorkstationNotFound(id);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanApproveWakeCapability(actor, device.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller must hold Administrator role in the workstation's site to approve wake capabilities.");
        }

        if (request is null ||
            string.IsNullOrWhiteSpace(request.ApprovedMacAddress) ||
            string.IsNullOrWhiteSpace(request.ApprovedSubnetCidr) ||
            string.IsNullOrWhiteSpace(request.ApprovedBroadcastAddress))
        {
            return HiveApiEndpoints.ValidationProblem(
                "ApprovedMacAddress, ApprovedSubnetCidr, and ApprovedBroadcastAddress are required.");
        }

        if (!WakeNetworkValidator.TryNormalizeMacAddress(request.ApprovedMacAddress, out var normalizedMac, out _))
        {
            return HiveApiEndpoints.ValidationProblem("ApprovedMacAddress must be a valid unicast MAC address.");
        }

        if (!WakeNetworkValidator.TryValidatePrivateSubnetAndBroadcast(
                request.ApprovedSubnetCidr,
                request.ApprovedBroadcastAddress,
                out var netReason))
        {
            return HiveApiEndpoints.ValidationProblem(
                $"ApprovedSubnetCidr and ApprovedBroadcastAddress must describe a valid RFC1918 private subnet and directed broadcast ({netReason}).");
        }

        if (request.IsApprovedRelay &&
            !string.IsNullOrWhiteSpace(request.RelayZoneTag) &&
            request.RelayZoneTag.Contains("evidence", StringComparison.OrdinalIgnoreCase))
        {
            return HiveApiEndpoints.ValidationProblem(
                "Workstations in an evidence network zone cannot be approved as Wake-on-LAN relays.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var approved = await powerRepository.ApproveCapabilityAsync(
            device.DeviceId,
            device.SiteId,
            normalizedMac,
            request.ApprovedSubnetCidr,
            request.ApprovedBroadcastAddress,
            request.IsApprovedRelay,
            request.RelayZoneTag,
            actor.UserSid,
            nowUtc,
            cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "WakeCapabilityApproved",
                "WakeCapability",
                device.DeviceId.ToString("D"),
                "Success",
                device.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    macAddress = approved.MacAddress,
                    subnetCidr = approved.SubnetCidr,
                    broadcastAddress = approved.BroadcastAddress,
                    isApprovedRelay = approved.IsApprovedRelay,
                    relayZoneTag = approved.RelayZoneTag
                })),
            cancellationToken);

        return Results.Ok(approved);
    }

    private static async Task<IResult> CreateWake(
        Guid id,
        CreateWakeRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IPowerRepository powerRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var device = await deviceRepository.GetByIdAsync(id, cancellationToken);
        if (device is null)
        {
            return WorkstationNotFound(id);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanRequestWake(actor, device.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to request Wake-on-LAN for this site.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Reason is required.");
        }

        if (request.Reason.Trim().Length > MaxReasonLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Reason cannot exceed {MaxReasonLength} characters.");
        }

        if (request.ExpiryMinutes is < 1 or > 1440)
        {
            return HiveApiEndpoints.ValidationProblem("ExpiryMinutes must be between 1 and 1440.");
        }

        if (device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Workstation is not active",
                $"Workstation '{id:D}' is in enrollment state '{device.EnrollmentState}'.");
        }

        var targetCap = await powerRepository.GetCapabilityAsync(id, cancellationToken);
        if (targetCap is null || !targetCap.IsApproved)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Wake capability not approved",
                $"Workstation '{id:D}' does not have an Admin-approved Wake-on-LAN capability.");
        }

        if (!WakeNetworkValidator.TryNormalizeMacAddress(targetCap.MacAddress, out _, out _) ||
            !WakeNetworkValidator.TryValidatePrivateSubnetAndBroadcast(targetCap.SubnetCidr, targetCap.BroadcastAddress, out _))
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Wake capability invalid",
                $"Workstation '{id:D}' does not have a valid RFC1918 Wake-on-LAN configuration.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var siteDevices = await deviceRepository.ListAsync(siteId: device.SiteId, allSites: true, cancellationToken: cancellationToken);
        var siteCapabilities = await powerRepository.ListCapabilitiesBySiteAsync(device.SiteId, cancellationToken);
        var relay = SelectEligibleRelay(siteDevices, siteCapabilities, targetCap, device, nowUtc);
        if (relay is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "No eligible Wake-on-LAN relay available",
                $"No online, wired, approved non-evidence relay was found in subnet '{targetCap.SubnetCidr}' for site '{device.SiteId}'.");
        }

        var idempotencyKey = ResolveIdempotencyKey(request.IdempotencyKey, context);
        var wakeRequest = BuildQueuedWakeRequest(
            device,
            relay.DeviceId,
            actor.UserSid,
            request.Reason.Trim(),
            request.ScheduledForUtc,
            request.ExpiryMinutes,
            request.FollowUpRdpRequested,
            nowUtc);

        var createResult = await powerRepository.CreateWakeRequestAsync(
            wakeRequest,
            idempotencyKey,
            nowUtc,
            cancellationToken);

        if (createResult.Status == CreateWakeRequestStatus.RateLimited)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status429TooManyRequests,
                "Wake request rate limit exceeded",
                createResult.ErrorDetail);
        }

        if (createResult.Status == CreateWakeRequestStatus.IdempotentReplay)
        {
            return Results.Ok(createResult.Request);
        }

        var created = createResult.Request!;
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "WakeRequested",
                "WakeRequest",
                created.WakeRequestId.ToString("D"),
                "Success",
                created.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    targetDeviceId = created.TargetDeviceId,
                    assignedRelayDeviceId = created.AssignedRelayDeviceId,
                    followUpRdpRequested = created.FollowUpRdpRequested,
                    reason = created.Reason
                })),
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/wake-requests/{created.WakeRequestId:D}",
            created);
    }

    private static async Task<IResult> CreateBulkWake(
        BulkWakeRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IPowerRepository powerRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.SiteId))
        {
            return HiveApiEndpoints.ValidationProblem("SiteId is required.");
        }

        var siteId = request.SiteId.Trim();
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanRequestWake(actor, siteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to request Wake-on-LAN for this site.");
        }

        if (!request.Confirmed)
        {
            return HiveApiEndpoints.ValidationProblem("Bulk wake requires Confirmed=true.");
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Reason is required.");
        }

        if (request.Reason.Trim().Length > MaxReasonLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Reason cannot exceed {MaxReasonLength} characters.");
        }

        if (request.TargetDeviceIds is null || request.TargetDeviceIds.Count < 1 || request.TargetDeviceIds.Count > MaxBulkTargets)
        {
            return HiveApiEndpoints.ValidationProblem($"TargetDeviceIds must contain between 1 and {MaxBulkTargets} devices.");
        }

        if (request.ExpiryMinutes is < 1 or > 1440)
        {
            return HiveApiEndpoints.ValidationProblem("ExpiryMinutes must be between 1 and 1440.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var siteDevices = await deviceRepository.ListAsync(siteId: siteId, allSites: true, cancellationToken: cancellationToken);
        var siteDeviceMap = siteDevices.ToDictionary(static d => d.DeviceId);
        var siteCapabilities = await powerRepository.ListCapabilitiesBySiteAsync(siteId, cancellationToken);
        var siteCapabilityMap = siteCapabilities.ToDictionary(static c => c.DeviceId);

        var idempotencyKey = ResolveIdempotencyKey(request.IdempotencyKey, context);
        var reason = request.Reason.Trim();
        var accepted = new List<WakeRequestDto>();
        var rejections = new List<string>();

        foreach (var targetDeviceId in request.TargetDeviceIds.Distinct())
        {
            if (targetDeviceId == Guid.Empty)
            {
                rejections.Add($"{targetDeviceId:D}: Invalid device identifier.");
                continue;
            }

            if (!siteDeviceMap.TryGetValue(targetDeviceId, out var targetDevice))
            {
                var otherDevice = await deviceRepository.GetByIdAsync(targetDeviceId, cancellationToken);
                rejections.Add(otherDevice is null
                    ? $"{targetDeviceId:D}: Workstation not found."
                    : $"{targetDeviceId:D}: Workstation belongs to site '{otherDevice.SiteId}', expected '{siteId}'.");
                continue;
            }

            if (targetDevice.EnrollmentState != EnrollmentState.Active)
            {
                rejections.Add($"{targetDeviceId:D}: Workstation is in enrollment state '{targetDevice.EnrollmentState}'.");
                continue;
            }

            if (!siteCapabilityMap.TryGetValue(targetDeviceId, out var targetCap) || !targetCap.IsApproved)
            {
                rejections.Add($"{targetDeviceId:D}: Wake capability is not approved.");
                continue;
            }

            if (!WakeNetworkValidator.TryNormalizeMacAddress(targetCap.MacAddress, out _, out _) ||
                !WakeNetworkValidator.TryValidatePrivateSubnetAndBroadcast(targetCap.SubnetCidr, targetCap.BroadcastAddress, out _))
            {
                rejections.Add($"{targetDeviceId:D}: Wake capability network configuration is invalid.");
                continue;
            }

            var relay = SelectEligibleRelay(siteDevices, siteCapabilities, targetCap, targetDevice, nowUtc);
            if (relay is null)
            {
                rejections.Add($"{targetDeviceId:D}: No eligible Wake-on-LAN relay available in subnet '{targetCap.SubnetCidr}'.");
                continue;
            }

            var wakeRequest = BuildQueuedWakeRequest(
                targetDevice,
                relay.DeviceId,
                actor.UserSid,
                reason,
                request.ScheduledForUtc,
                request.ExpiryMinutes,
                followUpRdpRequested: false,
                nowUtc);

            var createResult = await powerRepository.CreateWakeRequestAsync(
                wakeRequest,
                idempotencyKey,
                nowUtc,
                cancellationToken);

            if (createResult.Status == CreateWakeRequestStatus.RateLimited)
            {
                rejections.Add($"{targetDeviceId:D}: Rate limit exceeded (max 5 wake requests per 15 minutes).");
                continue;
            }

            if (createResult.Request is not null)
            {
                accepted.Add(createResult.Request);
            }
        }

        var batchId = Guid.NewGuid();
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "BulkWakeRequested",
                "WakeBatch",
                batchId.ToString("D"),
                accepted.Count > 0 ? "Success" : "Rejected",
                siteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    batchId,
                    acceptedCount = accepted.Count,
                    rejectedCount = rejections.Count,
                    reason
                })),
            cancellationToken);

        return Results.Ok(new BulkWakeResponse(
            batchId,
            accepted.Count,
            rejections.Count,
            accepted,
            rejections));
    }

    private static async Task<IResult> ListWakeRequests(
        Guid? targetDeviceId,
        string? siteId,
        HttpContext context,
        IPowerRepository powerRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!CanViewWakeRequests(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view Wake-on-LAN requests.");
        }

        string? normalizedSite = string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim();
        if (normalizedSite is not null && !actor.CanAccessSite(normalizedSite))
        {
            return HiveApiEndpoints.ForbiddenProblem($"Caller does not have access to site '{normalizedSite}'.");
        }

        var items = await powerRepository.ListWakeRequestsAsync(
            normalizedSite,
            targetDeviceId,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);

        return Results.Ok(items);
    }

    private static async Task<IResult> GetWakeRequest(
        Guid id,
        HttpContext context,
        IPowerRepository powerRepository,
        CancellationToken cancellationToken)
    {
        var wake = await powerRepository.GetWakeRequestAsync(id, cancellationToken);
        if (wake is null)
        {
            return WakeRequestNotFound(id);
        }

        var actor = context.User.ToActorIdentity();
        if (!CanViewWakeRequests(actor) || !actor.CanAccessSite(wake.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view this Wake-on-LAN request.");
        }

        return Results.Ok(wake);
    }

    private static async Task<IResult> CancelWakeRequest(
        Guid id,
        HttpContext context,
        IPowerRepository powerRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await powerRepository.GetWakeRequestAsync(id, cancellationToken);
        if (existing is null)
        {
            return WakeRequestNotFound(id);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanRequestWake(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to cancel Wake-on-LAN requests for this site.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var cancelResult = await powerRepository.CancelWakeRequestAsync(id, nowUtc, cancellationToken);
        if (cancelResult.Status == CancelWakeRequestStatus.NotFound)
        {
            return WakeRequestNotFound(id);
        }

        if (cancelResult.Status == CancelWakeRequestStatus.IllegalState || cancelResult.Request is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Wake request cannot be cancelled",
                cancelResult.ErrorDetail);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "WakeCancelled",
                "WakeRequest",
                id.ToString("D"),
                "Success",
                cancelResult.Request.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    previousState = existing.State,
                    currentState = cancelResult.Request.State
                })),
            cancellationToken);

        return Results.Ok(cancelResult.Request);
    }

    private static async Task<IResult> GetAgentWakePermits(
        HttpContext context,
        IDeviceRepository deviceRepository,
        IPowerRepository powerRepository,
        WakePermitSigningService signingService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (device is null || device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.ForbiddenProblem("Device is not active.");
        }

        var relayCap = await powerRepository.GetCapabilityAsync(deviceId, cancellationToken);
        if (!IsActiveApprovedWiredRelay(relayCap))
        {
            return Results.Ok(new AgentWakePermitsResponse(
                nowUtc,
                signingService.PublicKeyPem,
                Array.Empty<WakeRelayPermitDto>()));
        }

        var candidates = await powerRepository.ListActivePermitsForRelayAsync(deviceId, nowUtc, cancellationToken);
        var permits = new List<WakeRelayPermitDto>(candidates.Count);

        foreach (var candidate in candidates)
        {
            var targetCap = candidate.TargetCapability;
            if (!WakeNetworkValidator.TryNormalizeMacAddress(targetCap.MacAddress, out var normalizedMac, out _) ||
                !WakeNetworkValidator.TryValidatePrivateSubnetAndBroadcast(targetCap.SubnetCidr, targetCap.BroadcastAddress, out _))
            {
                continue;
            }

            if (!string.Equals(relayCap!.SubnetCidr.Trim(), targetCap.SubnetCidr.Trim(), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(relayCap.BroadcastAddress.Trim(), targetCap.BroadcastAddress.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            permits.Add(signingService.SignPermit(
                candidate.Request.WakeRequestId,
                deviceId,
                candidate.Request.TargetDeviceId,
                normalizedMac,
                targetCap.SubnetCidr.Trim(),
                targetCap.BroadcastAddress.Trim(),
                nowUtc,
                candidate.Request.ExpiresAtUtc));
        }

        return Results.Ok(new AgentWakePermitsResponse(
            nowUtc,
            signingService.PublicKeyPem,
            permits));
    }

    private static async Task<IResult> ReportWakeAttempt(
        Guid id,
        ReportWakeAttemptRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IPowerRepository powerRepository,
        IAuditRepository auditRepository,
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
            return HiveApiEndpoints.ForbiddenProblem("Device is not active.");
        }

        if (request is null || request.PermitId == Guid.Empty)
        {
            return HiveApiEndpoints.ValidationProblem("PermitId must be a non-empty GUID.");
        }

        if (!string.Equals(request.Outcome, "Sent", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(request.Outcome, "Failed", StringComparison.OrdinalIgnoreCase))
        {
            return HiveApiEndpoints.ValidationProblem("Outcome must be 'Sent' or 'Failed'.");
        }

        if (!string.IsNullOrWhiteSpace(request.Message) && request.Message.Trim().Length > MaxMessageLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Message cannot exceed {MaxMessageLength} characters.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var attemptResult = await powerRepository.RecordWakeAttemptAsync(
            id,
            deviceId,
            request.PermitId,
            request.Outcome.Trim(),
            request.Message,
            nowUtc,
            cancellationToken);

        switch (attemptResult.Status)
        {
            case RecordWakeAttemptStatus.NotFound:
                return WakeRequestNotFound(id);

            case RecordWakeAttemptStatus.WrongRelay:
                return HiveApiEndpoints.ForbiddenProblem(
                    attemptResult.ErrorDetail ?? "Wake request is assigned to a different relay.");

            case RecordWakeAttemptStatus.IllegalTransition:
                return HiveApiEndpoints.Problem(
                    StatusCodes.Status409Conflict,
                    "Illegal wake attempt transition",
                    attemptResult.ErrorDetail);

            case RecordWakeAttemptStatus.Success:
                var updated = attemptResult.Request!;
                await auditRepository.AppendAsync(
                    AuditEvent.Create(
                        "Device",
                        deviceId.ToString("D"),
                        "WakeAttemptRecorded",
                        "WakeRequest",
                        updated.WakeRequestId.ToString("D"),
                        string.Equals(request.Outcome, "Sent", StringComparison.OrdinalIgnoreCase) ? "Sent" : "Failed",
                        updated.SiteId,
                        CorrelationIdMiddleware.GetCorrelationId(context),
                        nowUtc,
                        JsonSerializer.Serialize(new
                        {
                            permitId = request.PermitId,
                            outcome = request.Outcome.Trim(),
                            state = updated.State,
                            message = updated.LastMessage
                        })),
                    cancellationToken);

                return Results.Ok(updated);

            default:
                return HiveApiEndpoints.ValidationProblem("Unable to record wake attempt.");
        }
    }

    private static Device? SelectEligibleRelay(
        IReadOnlyList<Device> siteDevices,
        IReadOnlyList<WakeCapabilityDto> siteCapabilities,
        WakeCapabilityDto targetCap,
        Device targetDevice,
        DateTimeOffset utcNow)
    {
        var capByDeviceId = siteCapabilities.ToDictionary(static c => c.DeviceId);
        return siteDevices
            .Where(candidate =>
                capByDeviceId.TryGetValue(candidate.DeviceId, out var relayCap) &&
                WakeNetworkValidator.IsRelayEligibleForTarget(
                    relayCap,
                    candidate,
                    targetCap,
                    targetDevice,
                    utcNow,
                    out _))
            .OrderByDescending(static d => d.LastSeenUtc ?? DateTimeOffset.MinValue)
            .ThenBy(static d => d.DeviceId)
            .FirstOrDefault();
    }

    private static WakeRequestDto BuildQueuedWakeRequest(
        Device targetDevice,
        Guid relayDeviceId,
        string requestedBySid,
        string reason,
        DateTimeOffset? scheduledForUtc,
        int expiryMinutes,
        bool followUpRdpRequested,
        DateTimeOffset nowUtc)
    {
        var expiryAnchor = scheduledForUtc.HasValue && scheduledForUtc.Value > nowUtc
            ? scheduledForUtc.Value
            : nowUtc;

        return new WakeRequestDto(
            WakeRequestId: Guid.NewGuid(),
            TargetDeviceId: targetDevice.DeviceId,
            TargetHostname: targetDevice.Hostname,
            SiteId: targetDevice.SiteId,
            State: nameof(WakeRequestState.Queued),
            Reason: reason,
            RequestedBySid: requestedBySid,
            AssignedRelayDeviceId: relayDeviceId,
            CreatedAtUtc: nowUtc,
            ScheduledForUtc: scheduledForUtc,
            ExpiresAtUtc: expiryAnchor.AddMinutes(expiryMinutes),
            SentAtUtc: null,
            ConfirmedAtUtc: null,
            FollowUpRdpRequested: followUpRdpRequested,
            LastMessage: null);
    }

    private static bool IsActiveApprovedWiredRelay(WakeCapabilityDto? relayCap) =>
        relayCap is not null &&
        relayCap.IsApproved &&
        relayCap.IsApprovedRelay &&
        relayCap.IsWiredEthernet &&
        (string.IsNullOrWhiteSpace(relayCap.RelayZoneTag) ||
         !relayCap.RelayZoneTag.Contains("evidence", StringComparison.OrdinalIgnoreCase)) &&
        WakeNetworkValidator.TryValidatePrivateSubnetAndBroadcast(relayCap.SubnetCidr, relayCap.BroadcastAddress, out _);

    private static bool CanViewWakeRequests(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(
            HiveRole.Administrator,
            HiveRole.Supervisor,
            HiveRole.RemoteAccess,
            HiveRole.Auditor);

    private static string? ResolveIdempotencyKey(string? bodyKey, HttpContext context)
    {
        if (!string.IsNullOrWhiteSpace(bodyKey))
        {
            return bodyKey.Trim();
        }

        return context.Request.Headers.TryGetValue(ProtocolConstants.IdempotencyKeyHeader, out var values)
            ? values.FirstOrDefault()?.Trim()
            : null;
    }

    private static IResult WorkstationNotFound(Guid deviceId) =>
        HiveApiEndpoints.Problem(
            StatusCodes.Status404NotFound,
            "Workstation not found",
            $"Workstation '{deviceId:D}' was not found.");

    private static IResult WakeRequestNotFound(Guid wakeRequestId) =>
        HiveApiEndpoints.Problem(
            StatusCodes.Status404NotFound,
            "Wake request not found",
            $"Wake request '{wakeRequestId:D}' was not found.");
}
