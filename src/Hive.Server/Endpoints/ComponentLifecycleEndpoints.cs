using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Devices;
using Hive.Domain.Enrollment;
using Hive.Domain.Identity;
using Hive.Domain.Lifecycle;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Hive.Server.Services;

namespace Hive.Server.Endpoints;

public static class ComponentLifecycleEndpoints
{
    private const int MaxReasonLength = 256;
    private const int MaxMessageLength = 1024;

    public static RouteGroupBuilder MapComponentLifecycleEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/component-releases", ListComponentReleases)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/component-releases", CreateComponentRelease)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/component-releases/{releaseId:guid}/approve", ApproveComponentRelease)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/component-releases/{releaseId:guid}/revoke", RevokeComponentRelease)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/component-releases/trust-bundle", GetTrustBundle)
            .RequireAuthorization(HiveAuthPolicies.UserOrDevice);

        api.MapGet("/update-rings", ListUpdateRings)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/update-rings", CreateUpdateRing)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/update-rings/{ringId:guid}/pause", PauseUpdateRing)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/update-rings/{ringId:guid}/resume", ResumeUpdateRing)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/component-rollouts", CreateComponentRollout)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/component-rollouts/attempts", ListRolloutAttempts)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/agent/component-updates", GetAgentComponentUpdates)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/agent/component-updates/{attemptId:guid}/events", RecordAgentComponentUpdateEvent)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        return api;
    }

    private static async Task<IResult> ListComponentReleases(
        string? component,
        HttpContext context,
        IComponentLifecycleRepository lifecycleRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewSoftwareCatalogue(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view component releases.");
        }

        var releases = await lifecycleRepository.ListReleasesAsync(component, cancellationToken);
        return Results.Ok(releases.Select(static r => r.ToDto()).ToArray());
    }

    private static async Task<IResult> CreateComponentRelease(
        CreateComponentReleaseRequest? request,
        HttpContext context,
        IComponentLifecycleRepository lifecycleRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanPublishComponentRelease(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to publish component releases.");
        }

        if (request is null ||
            string.IsNullOrWhiteSpace(request.Component) ||
            string.IsNullOrWhiteSpace(request.Version) ||
            string.IsNullOrWhiteSpace(request.Architecture) ||
            string.IsNullOrWhiteSpace(request.MinServerProtocolVersion) ||
            string.IsNullOrWhiteSpace(request.MaxServerProtocolVersion) ||
            string.IsNullOrWhiteSpace(request.PackageSha256) ||
            string.IsNullOrWhiteSpace(request.InstallProfile))
        {
            return HiveApiEndpoints.ValidationProblem(
                "Component, Version, Architecture, protocol bounds, PackageSha256, and InstallProfile are required.");
        }

        if (!Enum.TryParse<HiveComponentKind>(request.Component.Trim(), ignoreCase: true, out var componentKind) ||
            !Enum.IsDefined(componentKind))
        {
            return HiveApiEndpoints.ValidationProblem(
                "Component must be one of Agent, App, Widget, or Broker.");
        }

        if (request.MonotonicSequence <= 0)
        {
            return HiveApiEndpoints.ValidationProblem("MonotonicSequence must be greater than zero.");
        }

        if (request.MinOsBuild < 0 || request.MinIpcVersion < 1 || request.PackageSizeBytes < 0)
        {
            return HiveApiEndpoints.ValidationProblem(
                "MinOsBuild must be >= 0, MinIpcVersion >= 1, and PackageSizeBytes >= 0.");
        }

        if (request.PackageId == Guid.Empty)
        {
            return HiveApiEndpoints.ValidationProblem("PackageId must be a non-empty GUID.");
        }

        if (request.ValidDays is < 1 or > 3650)
        {
            return HiveApiEndpoints.ValidationProblem("ValidDays must be between 1 and 3650.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var dependencies = (request.Dependencies ?? Array.Empty<string>())
            .Where(static d => !string.IsNullOrWhiteSpace(d))
            .Select(static d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var record = new ComponentReleaseRecord(
            Guid.NewGuid(),
            componentKind.ToString(),
            request.Version.Trim(),
            request.Architecture.Trim(),
            request.MonotonicSequence,
            request.MinOsBuild,
            request.MinServerProtocolVersion.Trim(),
            request.MaxServerProtocolVersion.Trim(),
            request.MinIpcVersion,
            request.PackageId,
            request.PackageSha256.Trim().ToLowerInvariant(),
            request.PackageSizeBytes,
            request.InstallProfile.Trim(),
            string.IsNullOrWhiteSpace(request.ExpectedAuthenticodeThumbprint)
                ? null
                : request.ExpectedAuthenticodeThumbprint.Trim().ToUpperInvariant(),
            dependencies,
            string.IsNullOrWhiteSpace(request.RecoveryReference) ? null : request.RecoveryReference.Trim(),
            request.ValidDays,
            ComponentReleaseApprovalState.Draft,
            actor.UserSid,
            null,
            nowUtc,
            null,
            null,
            false,
            null,
            null,
            null);

        var result = await lifecycleRepository.CreateReleaseAsync(record, cancellationToken);
        if (!result.Success || result.Release is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Duplicate component release sequence",
                result.ErrorReason);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "ComponentReleaseCreated",
                "ComponentRelease",
                result.Release.ReleaseId.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    component = result.Release.Component,
                    version = result.Release.Version,
                    architecture = result.Release.Architecture,
                    monotonicSequence = result.Release.MonotonicSequence
                })),
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/component-releases/{result.Release.ReleaseId:D}",
            result.Release.ToDto());
    }

    private static async Task<IResult> ApproveComponentRelease(
        Guid releaseId,
        HttpContext context,
        IComponentLifecycleRepository lifecycleRepository,
        ComponentReleaseSigningService signingService,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var release = await lifecycleRepository.GetReleaseByIdAsync(releaseId, cancellationToken);
        if (release is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Component release not found",
                $"Component release '{releaseId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanApproveComponentRelease(actor, release.CreatedBySid))
        {
            return HiveApiEndpoints.ForbiddenProblem(
                "Caller must hold SoftwareApprover or Administrator role and cannot approve their own component release.");
        }

        if (release.IsRevoked || release.ApprovalState != ComponentReleaseApprovalState.Draft)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Component release cannot be approved",
                $"Component release '{releaseId}' is in state '{release.ApprovalState}' (revoked={release.IsRevoked}).");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var manifest = new ComponentReleaseManifestDto(
            release.ReleaseId,
            release.Component,
            release.Version,
            release.Architecture,
            release.MonotonicSequence,
            release.MinOsBuild,
            release.MinServerProtocolVersion,
            release.MaxServerProtocolVersion,
            release.MinIpcVersion,
            release.PackageId,
            release.PackageSha256,
            release.PackageSizeBytes,
            release.InstallProfile,
            release.ExpectedAuthenticodeThumbprint,
            release.Dependencies,
            release.RecoveryReference,
            signingService.KeyId,
            nowUtc,
            nowUtc.AddDays(release.ValidDays));

        var envelope = signingService.SignManifest(manifest);
        var updated = await lifecycleRepository.ApproveAndSignReleaseAsync(
            releaseId,
            actor.UserSid,
            nowUtc,
            envelope,
            cancellationToken);

        if (updated is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Component release cannot be approved",
                $"Component release '{releaseId}' was concurrently modified or is no longer Draft.");
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "ComponentReleaseApproved",
                "ComponentRelease",
                updated.ReleaseId.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    component = updated.Component,
                    version = updated.Version,
                    monotonicSequence = updated.MonotonicSequence,
                    keyId = envelope.Manifest.KeyId
                })),
            cancellationToken);

        return Results.Ok(updated.ToDto());
    }

    private static async Task<IResult> RevokeComponentRelease(
        Guid releaseId,
        RevokeComponentReleaseRequest? request,
        HttpContext context,
        IComponentLifecycleRepository lifecycleRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanPublishComponentRelease(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to revoke component releases.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Revocation Reason is required.");
        }

        var existing = await lifecycleRepository.GetReleaseByIdAsync(releaseId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Component release not found",
                $"Component release '{releaseId}' was not found.");
        }

        if (existing.IsRevoked)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Component release already revoked",
                $"Component release '{releaseId}' has already been revoked.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var reason = BoundString(request.Reason.Trim(), MaxReasonLength);
        var result = await lifecycleRepository.RevokeReleaseAsync(
            releaseId,
            actor.UserSid,
            reason,
            nowUtc,
            cancellationToken);

        if (result is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Component release not found",
                $"Component release '{releaseId}' was not found.");
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "ComponentReleaseRevoked",
                "ComponentRelease",
                result.Release.ReleaseId.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    reason,
                    cancelledAttemptsCount = result.CancelledAttemptsCount
                })),
            cancellationToken);

        return Results.Ok(result.Release.ToDto());
    }

    private static async Task<IResult> GetTrustBundle(
        HttpContext context,
        IDeviceRepository deviceRepository,
        ComponentReleaseSigningService signingService,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice)
        {
            if (actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
            {
                return HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required.");
            }

            var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
            if (device is null || device.EnrollmentState != EnrollmentState.Active)
            {
                return HiveApiEndpoints.ForbiddenProblem("Device is not active.");
            }
        }
        else if (!ScopeAuthorizationService.CanViewSoftwareCatalogue(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to retrieve the component trust bundle.");
        }

        return Results.Ok(signingService.GetTrustBundle(timeProvider.GetUtcNow()));
    }

    private static async Task<IResult> ListUpdateRings(
        string? siteId,
        HttpContext context,
        IComponentLifecycleRepository lifecycleRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        var trimmedSite = string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim();

        if (trimmedSite is not null)
        {
            if (!ScopeAuthorizationService.CanManageUpdateRings(actor, trimmedSite) &&
                !ScopeAuthorizationService.CanViewDeployments(actor, trimmedSite))
            {
                return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view update rings for this site.");
            }
        }
        else if (actor.IsDevice || !actor.HasAnyRole(
                     HiveRole.Administrator,
                     HiveRole.SoftwareAdmin,
                     HiveRole.SoftwareApprover,
                     HiveRole.Supervisor,
                     HiveRole.Auditor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view update rings.");
        }

        var rings = await lifecycleRepository.ListRingsAsync(
            trimmedSite,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);

        return Results.Ok(rings);
    }

    private static async Task<IResult> CreateUpdateRing(
        CreateUpdateRingRequest? request,
        HttpContext context,
        IComponentLifecycleRepository lifecycleRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null ||
            string.IsNullOrWhiteSpace(request.Name) ||
            string.IsNullOrWhiteSpace(request.SiteId) ||
            string.IsNullOrWhiteSpace(request.Stage))
        {
            return HiveApiEndpoints.ValidationProblem("Name, SiteId, and Stage are required.");
        }

        var siteId = request.SiteId.Trim();
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageUpdateRings(actor, siteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage update rings for this site.");
        }

        if (!Enum.TryParse<UpdateRingStage>(request.Stage.Trim(), ignoreCase: true, out var stage) ||
            !Enum.IsDefined(stage))
        {
            return HiveApiEndpoints.ValidationProblem("Stage must be one of LabPilot, Limited, or Broader.");
        }

        if (request.MaxConcurrentDevices < 1 || request.FailurePauseThreshold < 1)
        {
            return HiveApiEndpoints.ValidationProblem(
                "MaxConcurrentDevices and FailurePauseThreshold must be at least 1.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var ring = new UpdateRingDto(
            Guid.NewGuid(),
            request.Name.Trim(),
            siteId,
            stage.ToString(),
            request.MaxConcurrentDevices,
            request.FailurePauseThreshold,
            IsPaused: false,
            FailureCount: 0,
            CreatedAtUtc: nowUtc,
            UpdatedAtUtc: nowUtc);

        var result = await lifecycleRepository.CreateRingAsync(ring, cancellationToken);
        if (!result.Success || result.Ring is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Duplicate update ring",
                result.ErrorReason);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "UpdateRingCreated",
                "UpdateRing",
                result.Ring.RingId.ToString("D"),
                "Success",
                result.Ring.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    name = result.Ring.Name,
                    stage = result.Ring.Stage,
                    maxConcurrentDevices = result.Ring.MaxConcurrentDevices,
                    failurePauseThreshold = result.Ring.FailurePauseThreshold
                })),
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/update-rings/{result.Ring.RingId:D}",
            result.Ring);
    }

    private static Task<IResult> PauseUpdateRing(
        Guid ringId,
        HttpContext context,
        IComponentLifecycleRepository lifecycleRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        SetRingPausedStateAsync(ringId, true, context, lifecycleRepository, auditRepository, timeProvider, cancellationToken);

    private static Task<IResult> ResumeUpdateRing(
        Guid ringId,
        HttpContext context,
        IComponentLifecycleRepository lifecycleRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        SetRingPausedStateAsync(ringId, false, context, lifecycleRepository, auditRepository, timeProvider, cancellationToken);

    private static async Task<IResult> SetRingPausedStateAsync(
        Guid ringId,
        bool isPaused,
        HttpContext context,
        IComponentLifecycleRepository lifecycleRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await lifecycleRepository.GetRingByIdAsync(ringId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Update ring not found",
                $"Update ring '{ringId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageUpdateRings(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage update rings for this site.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var updated = await lifecycleRepository.SetRingPausedAsync(ringId, isPaused, nowUtc, cancellationToken);
        if (updated is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Update ring not found",
                $"Update ring '{ringId}' was not found.");
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                isPaused ? "UpdateRingPaused" : "UpdateRingResumed",
                "UpdateRing",
                updated.RingId.ToString("D"),
                "Success",
                updated.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    name = updated.Name,
                    isPaused = updated.IsPaused,
                    failureCount = updated.FailureCount
                })),
            cancellationToken);

        return Results.Ok(updated);
    }

    private static async Task<IResult> CreateComponentRollout(
        AssignComponentRolloutRequest? request,
        HttpContext context,
        IComponentLifecycleRepository lifecycleRepository,
        IDeviceRepository deviceRepository,
        DeploymentControlState controlState,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null ||
            request.ReleaseId == Guid.Empty ||
            request.RingId == Guid.Empty ||
            request.TargetDeviceIds is null ||
            request.TargetDeviceIds.Count == 0 ||
            request.TargetDeviceIds.Any(static id => id == Guid.Empty))
        {
            return HiveApiEndpoints.ValidationProblem(
                "Valid ReleaseId, RingId, and at least one non-empty TargetDeviceIds entry are required.");
        }

        var ring = await lifecycleRepository.GetRingByIdAsync(request.RingId, cancellationToken);
        if (ring is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Update ring not found",
                $"Update ring '{request.RingId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageUpdateRings(actor, ring.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage rollouts for this site.");
        }

        if (!request.Confirmed)
        {
            return HiveApiEndpoints.ValidationProblem("Component rollout creation must be explicitly confirmed (Confirmed=true).");
        }

        if (request.AllowRollback)
        {
            if (string.IsNullOrWhiteSpace(request.RollbackPermitReason))
            {
                return HiveApiEndpoints.ValidationProblem("RollbackPermitReason is required when AllowRollback is true.");
            }

            if (request.RollbackPermitValidHours is < 1 or > 720)
            {
                return HiveApiEndpoints.ValidationProblem("RollbackPermitValidHours must be between 1 and 720.");
            }
        }

        var control = controlState.GetSnapshot();
        if (control.DeploymentsPaused)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Emergency stop active",
                string.IsNullOrWhiteSpace(control.PauseReason)
                    ? "Component rollouts are blocked while emergency stop is active."
                    : $"Component rollouts are blocked while emergency stop is active ({control.PauseReason}).");
        }

        if (ring.IsPaused)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Update ring paused",
                $"Update ring '{ring.Name}' is currently paused and cannot accept new rollouts.");
        }

        var release = await lifecycleRepository.GetReleaseByIdAsync(request.ReleaseId, cancellationToken);
        if (release is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Component release not found",
                $"Component release '{request.ReleaseId}' was not found.");
        }

        if (release.IsRevoked ||
            release.ApprovalState != ComponentReleaseApprovalState.Approved ||
            release.SignedEnvelope is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Component release not eligible for rollout",
                $"Component release '{release.ReleaseId}' must be Approved, signed, and not revoked.");
        }

        var distinctDeviceIds = request.TargetDeviceIds.Distinct().ToArray();
        var targetDevices = new List<Device>(distinctDeviceIds.Length);
        foreach (var deviceId in distinctDeviceIds)
        {
            var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
            if (device is null)
            {
                return HiveApiEndpoints.ValidationProblem($"Target device '{deviceId}' was not found.");
            }

            if (!actor.CanAccessSite(device.SiteId))
            {
                return HiveApiEndpoints.ForbiddenProblem(
                    $"Caller is not authorized to roll out updates to device '{deviceId}' in site '{device.SiteId}'.");
            }

            if (!string.Equals(device.SiteId, ring.SiteId, StringComparison.OrdinalIgnoreCase))
            {
                return HiveApiEndpoints.ValidationProblem(
                    $"Target device '{deviceId}' belongs to site '{device.SiteId}', not ring site '{ring.SiteId}'.");
            }

            if (device.EnrollmentState != EnrollmentState.Active)
            {
                return HiveApiEndpoints.Problem(
                    StatusCodes.Status409Conflict,
                    "Target device not active",
                    $"Target device '{deviceId}' is in enrollment state '{device.EnrollmentState}'.");
            }

            targetDevices.Add(device);
        }

        var nowUtc = timeProvider.GetUtcNow();
        var attempts = new List<ComponentUpdateAttemptDto>(targetDevices.Count);
        var permits = new List<ComponentRollbackPermitDto>();

        foreach (var device in targetDevices)
        {
            Guid? permitId = null;
            if (request.AllowRollback)
            {
                var fromSequence = await lifecycleRepository.GetLatestVerifiedSequenceAsync(
                    device.DeviceId,
                    release.Component,
                    cancellationToken);

                var permit = new ComponentRollbackPermitDto(
                    Guid.NewGuid(),
                    device.DeviceId,
                    release.ReleaseId,
                    release.Component,
                    fromSequence,
                    release.MonotonicSequence,
                    BoundString(request.RollbackPermitReason!.Trim(), MaxReasonLength),
                    actor.UserSid,
                    nowUtc,
                    nowUtc.AddHours(request.RollbackPermitValidHours));
                permits.Add(permit);
                permitId = permit.PermitId;
            }

            attempts.Add(new ComponentUpdateAttemptDto(
                Guid.NewGuid(),
                release.ReleaseId,
                ring.RingId,
                device.DeviceId,
                release.Component,
                release.Version,
                release.MonotonicSequence,
                nameof(ComponentUpdateState.Pending),
                "rollout_queued",
                permitId,
                nowUtc));
        }

        var rolloutResult = await lifecycleRepository.CreateRolloutAttemptsAsync(attempts, permits, cancellationToken);
        if (!rolloutResult.Success)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Rollout conflict",
                rolloutResult.ErrorReason);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "ComponentRolloutCreated",
                "ComponentRelease",
                release.ReleaseId.ToString("D"),
                "Success",
                ring.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    releaseId = release.ReleaseId,
                    ringId = ring.RingId,
                    component = release.Component,
                    version = release.Version,
                    targetCount = rolloutResult.Attempts.Count,
                    allowRollback = request.AllowRollback
                })),
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/component-rollouts/attempts?ringId={ring.RingId:D}&releaseId={release.ReleaseId:D}",
            rolloutResult.Attempts);
    }

    private static async Task<IResult> ListRolloutAttempts(
        Guid? releaseId,
        Guid? ringId,
        Guid? deviceId,
        HttpContext context,
        IComponentLifecycleRepository lifecycleRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || !actor.HasAnyRole(
                HiveRole.Administrator,
                HiveRole.SoftwareAdmin,
                HiveRole.SoftwareApprover,
                HiveRole.Supervisor,
                HiveRole.Auditor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view component rollout attempts.");
        }

        if (ringId.HasValue)
        {
            var ring = await lifecycleRepository.GetRingByIdAsync(ringId.Value, cancellationToken);
            if (ring is not null && !actor.CanAccessSite(ring.SiteId))
            {
                return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view rollout attempts for this site.");
            }
        }

        var attempts = await lifecycleRepository.ListAttemptsAsync(
            releaseId,
            ringId,
            deviceId,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);

        return Results.Ok(attempts);
    }

    private static async Task<IResult> GetAgentComponentUpdates(
        HttpContext context,
        IDeviceRepository deviceRepository,
        IComponentLifecycleRepository lifecycleRepository,
        ComponentReleaseSigningService signingService,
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

        var nowUtc = timeProvider.GetUtcNow();
        var pending = await lifecycleRepository.ListPendingForDeviceAsync(deviceId, nowUtc, cancellationToken);
        var bundle = signingService.GetTrustBundle(nowUtc);

        return Results.Ok(new AgentComponentSyncResponse(nowUtc, bundle, pending));
    }

    private static async Task<IResult> RecordAgentComponentUpdateEvent(
        Guid attemptId,
        ComponentUpdateEventRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IComponentLifecycleRepository lifecycleRepository,
        DeploymentControlState controlState,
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
            !Enum.TryParse<ComponentUpdateState>(request.State?.Trim(), ignoreCase: true, out var nextState) ||
            !Enum.IsDefined(nextState))
        {
            return HiveApiEndpoints.ValidationProblem("A valid ComponentUpdateState is required.");
        }

        if (string.IsNullOrWhiteSpace(request.ReasonCode))
        {
            return HiveApiEndpoints.ValidationProblem("ReasonCode is required.");
        }

        var existingAttempt = await lifecycleRepository.GetAttemptByIdAsync(attemptId, cancellationToken);
        if (existingAttempt is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Component update attempt not found",
                $"Component update attempt '{attemptId}' was not found.");
        }

        if (existingAttempt.DeviceId != deviceId)
        {
            return HiveApiEndpoints.ForbiddenProblem("Component update attempt belongs to another device.");
        }

        if (nextState == ComponentUpdateState.Installing)
        {
            var control = controlState.GetSnapshot();
            if (control.DeploymentsPaused)
            {
                return HiveApiEndpoints.Problem(
                    StatusCodes.Status409Conflict,
                    "Emergency stop active",
                    string.IsNullOrWhiteSpace(control.PauseReason)
                        ? "Component installation is blocked while emergency stop is active."
                        : $"Component installation is blocked while emergency stop is active ({control.PauseReason}).");
            }

            if (!request.LocalSafetyStatePreserved)
            {
                return HiveApiEndpoints.Problem(
                    StatusCodes.Status409Conflict,
                    "Local safety state not preserved",
                    "Component installation is blocked because LocalSafetyStatePreserved is false.");
            }
        }

        var nowUtc = timeProvider.GetUtcNow();
        var reasonCode = BoundString(request.ReasonCode.Trim(), MaxReasonLength);
        var message = string.IsNullOrWhiteSpace(request.Message)
            ? null
            : BoundString(request.Message.Trim(), MaxMessageLength);
        var observedVersion = string.IsNullOrWhiteSpace(request.ObservedVersion)
            ? null
            : request.ObservedVersion.Trim();

        var result = await lifecycleRepository.RecordUpdateEventAsync(
            attemptId,
            deviceId,
            nextState,
            reasonCode,
            observedVersion,
            request.LocalSafetyStatePreserved,
            message,
            nowUtc,
            cancellationToken);

        if (result.Status == RecordComponentUpdateEventStatus.NotFound)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Component update attempt not found",
                result.ErrorDetail);
        }

        if (result.Status == RecordComponentUpdateEventStatus.WrongDevice)
        {
            return HiveApiEndpoints.ForbiddenProblem("Component update attempt belongs to another device.");
        }

        if (result.Status == RecordComponentUpdateEventStatus.IllegalTransition)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Illegal component update state transition",
                result.ErrorDetail);
        }

        var updated = result.Attempt!;
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "Device",
                deviceId.ToString("D"),
                "ComponentUpdateEventRecorded",
                "ComponentUpdateAttempt",
                updated.AttemptId.ToString("D"),
                "Success",
                device.SiteId,
                correlationId,
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    releaseId = updated.ReleaseId,
                    ringId = updated.RingId,
                    state = updated.State,
                    reasonCode = updated.LastReasonCode,
                    observedVersion,
                    localSafetyStatePreserved = request.LocalSafetyStatePreserved
                })),
            cancellationToken);

        if (result.RingAutoPaused && result.Ring is not null)
        {
            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "System",
                    deviceId.ToString("D"),
                    "UpdateRingAutoPaused",
                    "UpdateRing",
                    result.Ring.RingId.ToString("D"),
                    "Success",
                    result.Ring.SiteId,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(new
                    {
                        ringName = result.Ring.Name,
                        failureCount = result.Ring.FailureCount,
                        failurePauseThreshold = result.Ring.FailurePauseThreshold
                    })),
                cancellationToken);
        }

        return Results.Ok(updated);
    }

    private static string BoundString(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
