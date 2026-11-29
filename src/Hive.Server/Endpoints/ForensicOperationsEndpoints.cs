using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Devices;
using Hive.Domain.Enrollment;
using Hive.Domain.Identity;
using Hive.Domain.Operations;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;

namespace Hive.Server.Endpoints;

public static class ForensicOperationsEndpoints
{
    public static RouteGroupBuilder MapForensicOperationsEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/operations/adapters", ListAdapters)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/operations/adapters", RegisterAdapter)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/agent/operations/events", IngestOperationEvent)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapGet("/operations/active", ListActiveOperations)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/operations/history", ListOperationHistory)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/operations/{operationId:guid}/release-lock", ReleaseOperationLock)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> ListAdapters(
        HttpContext context,
        IForensicOperationsRepository opsRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || actor.Roles.Count == 0)
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view adapter capabilities.");
        }

        var list = await opsRepository.ListAdaptersAsync(cancellationToken);
        return Results.Ok(list.Select(ToAdapterDto).ToArray());
    }

    private static async Task<IResult> RegisterAdapter(
        RegisterAdapterCapabilityRequest? request,
        HttpContext context,
        IForensicOperationsRepository opsRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageAdapterRegistry(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage forensic operation adapters.");
        }

        if (request is null ||
            string.IsNullOrWhiteSpace(request.ProductName) ||
            string.IsNullOrWhiteSpace(request.ProductVersion) ||
            string.IsNullOrWhiteSpace(request.AdapterSource) ||
            string.IsNullOrWhiteSpace(request.SchemaVersion))
        {
            return HiveApiEndpoints.ValidationProblem("ProductName, ProductVersion, AdapterSource, and SchemaVersion are required.");
        }

        if (request.PollingBudgetSeconds is < 1 or > 3600)
        {
            return HiveApiEndpoints.ValidationProblem("PollingBudgetSeconds must be between 1 and 3600.");
        }

        var (prodNameOk, cleanProductName, prodNameCode) = ForensicOperationSanitizer.ValidateSafeToken(request.ProductName, 128);
        var (prodVerOk, cleanProductVersion, prodVerCode) = ForensicOperationSanitizer.ValidateSafeToken(request.ProductVersion, 64);
        var (sourceOk, cleanAdapterSource, sourceCode) = ForensicOperationSanitizer.ValidateSafeToken(request.AdapterSource, 64);
        var (schemaOk, cleanSchemaVersion, schemaCode) = ForensicOperationSanitizer.ValidateSafeToken(request.SchemaVersion, 32);
        if (!prodNameOk || !prodVerOk || !sourceOk || !schemaOk ||
            string.IsNullOrWhiteSpace(cleanProductName) ||
            string.IsNullOrWhiteSpace(cleanProductVersion) ||
            string.IsNullOrWhiteSpace(cleanAdapterSource) ||
            string.IsNullOrWhiteSpace(cleanSchemaVersion))
        {
            return HiveApiEndpoints.ValidationProblem($"sensitive_case_field_rejected ({prodNameCode}/{prodVerCode}/{sourceCode}/{schemaCode}): Raw paths, case IDs, exhibit numbers, or command lines are prohibited.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var stored = await opsRepository.UpsertAdapterAsync(
            new AdapterCapabilityRecord(
                Guid.NewGuid(),
                cleanProductName,
                cleanProductVersion,
                cleanAdapterSource,
                cleanSchemaVersion,
                request.SupportsConfirmedStatus,
                request.SupportsProgress,
                request.SupportsEta,
                request.PollingBudgetSeconds,
                request.IsApproved,
                nowUtc),
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "ForensicAdapterRegistered",
            "AdapterCapability",
            stored.AdapterId.ToString("D"),
            "Success",
            null,
            nowUtc,
            new { stored.ProductName, stored.ProductVersion, stored.AdapterSource, stored.IsApproved },
            cancellationToken);

        return Results.Ok(ToAdapterDto(stored));
    }

    private static async Task<IResult> IngestOperationEvent(
        ForensicOperationEventRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IForensicOperationsRepository opsRepository,
        IOutboxRepository outboxRepository,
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
            request.OperationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.AdapterSource) ||
            string.IsNullOrWhiteSpace(request.ProductName) ||
            string.IsNullOrWhiteSpace(request.ProductVersion))
        {
            return HiveApiEndpoints.ValidationProblem("OperationId, AdapterSource, ProductName, and ProductVersion are required.");
        }

        if (!Enum.TryParse<ForensicOperationType>(request.OperationType?.Trim(), ignoreCase: true, out var opType) ||
            !Enum.IsDefined(opType))
        {
            return HiveApiEndpoints.ValidationProblem("OperationType is invalid.");
        }

        if (!Enum.TryParse<ForensicOperationStatus>(request.Status?.Trim(), ignoreCase: true, out var opStatus) ||
            !Enum.IsDefined(opStatus))
        {
            return HiveApiEndpoints.ValidationProblem("Status is invalid.");
        }

        if (!Enum.TryParse<ForensicOperationConfidence>(request.Confidence?.Trim(), ignoreCase: true, out var opConfidence) ||
            !Enum.IsDefined(opConfidence))
        {
            return HiveApiEndpoints.ValidationProblem("Confidence is invalid.");
        }

        var (phaseOk, cleanPhase, phaseCode) = ForensicOperationSanitizer.ValidateSafeToken(request.PhaseName, 64);
        var (errOk, cleanError, errCode) = ForensicOperationSanitizer.ValidateSafeToken(request.SafeErrorCategory, 64);
        var (etaOk, cleanEtaMethod, etaCode) = ForensicOperationSanitizer.ValidateSafeToken(request.EtaMethodology, 64);
        var (prodOk, cleanProductName, prodCode) = ForensicOperationSanitizer.ValidateSafeToken(request.ProductName, 128);
        var (verOk, cleanProductVersion, verCode) = ForensicOperationSanitizer.ValidateSafeToken(request.ProductVersion, 64);
        var (srcOk, cleanAdapterSource, srcCode) = ForensicOperationSanitizer.ValidateSafeToken(request.AdapterSource, 64);
        if (!phaseOk || !errOk || !etaOk || !prodOk || !verOk || !srcOk ||
            string.IsNullOrWhiteSpace(cleanProductName) ||
            string.IsNullOrWhiteSpace(cleanProductVersion) ||
            string.IsNullOrWhiteSpace(cleanAdapterSource))
        {
            return HiveApiEndpoints.ValidationProblem($"sensitive_case_field_rejected ({phaseCode}/{errCode}/{etaCode}/{prodCode}/{verCode}/{srcCode}): Raw paths, case IDs, exhibit numbers, or command lines are prohibited.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var ingestion = await opsRepository.IngestOperationEventAsync(
            deviceId,
            device.SiteId,
            request,
            opType,
            opStatus,
            opConfidence,
            cleanAdapterSource,
            cleanProductName,
            cleanProductVersion,
            cleanPhase,
            cleanError,
            cleanEtaMethod,
            nowUtc,
            cancellationToken);

        if (ingestion.DeviceMismatch)
        {
            return HiveApiEndpoints.ForbiddenProblem("OperationId belongs to another workstation.");
        }

        if (ingestion.Decision.IsDuplicate && ingestion.Operation is not null)
        {
            return Results.Ok(ToOperationDto(ingestion.Operation, ingestion.Adapter, nowUtc));
        }

        if (!ingestion.Decision.Accepted || ingestion.Operation is null)
        {
            var statusCode = string.Equals(ingestion.Decision.ReasonCode, "source_mismatch", StringComparison.Ordinal) ||
                             string.Equals(ingestion.Decision.ReasonCode, "terminal_state_immutable", StringComparison.Ordinal)
                ? StatusCodes.Status409Conflict
                : StatusCodes.Status400BadRequest;
            return HiveApiEndpoints.Problem(statusCode, "Operation event rejected", $"{ingestion.Decision.ReasonCode}: {ingestion.Decision.Message}");
        }

        var stored = ingestion.Operation;
        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                ForensicOperationPolicyEvaluator.IsTerminal(opStatus) ? $"ForensicOperation{opStatus}" : "ForensicOperationUpdated",
                stored.OperationId,
                stored.LastSequence,
                stored.SiteId,
                device.AssignedUserSid,
                nowUtc),
            cancellationToken);

        return Results.Ok(ToOperationDto(stored, ingestion.Adapter, nowUtc));
    }

    private static async Task<IResult> ListActiveOperations(
        string? siteId,
        Guid? deviceId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IForensicOperationsRepository opsRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        var dtos = await ListScopedOperationsCoreAsync(actor, siteId, deviceId, activeOnly: true, deviceRepository, opsRepository, timeProvider.GetUtcNow(), cancellationToken);
        return dtos is null
            ? HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view forensic operations for this scope.")
            : Results.Ok(dtos);
    }

    private static async Task<IResult> ListOperationHistory(
        string? siteId,
        Guid? deviceId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IForensicOperationsRepository opsRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        var dtos = await ListScopedOperationsCoreAsync(actor, siteId, deviceId, activeOnly: false, deviceRepository, opsRepository, timeProvider.GetUtcNow(), cancellationToken);
        return dtos is null
            ? HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view forensic operation history for this scope.")
            : Results.Ok(dtos);
    }

    private static async Task<IResult> ReleaseOperationLock(
        Guid operationId,
        ReleaseOperationLockRequest? request,
        HttpContext context,
        IForensicOperationsRepository opsRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Explicit audit Reason is required to release a forensic protection lock.");
        }

        var existing = await opsRepository.GetOperationByIdAsync(operationId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Operation not found", $"Operation '{operationId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanReleaseForensicLock(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to release forensic protection locks for this site.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var released = await opsRepository.ReleaseProtectionLockAsync(operationId, nowUtc, cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "ForensicProtectionLockReleased",
            "ForensicOperation",
            operationId.ToString("D"),
            "Success",
            existing.SiteId,
            nowUtc,
            new { reason = BoundString(request.Reason, 256), deviceId = existing.DeviceId },
            cancellationToken);

        var adapter = await opsRepository.FindAdapterAsync(released!.ProductName, released.ProductVersion, released.AdapterSource, cancellationToken);
        return Results.Ok(ToOperationDto(released, adapter, nowUtc));
    }

    private static async Task<ForensicOperationDto[]?> ListScopedOperationsCoreAsync(
        ActorIdentity actor,
        string? siteId,
        Guid? deviceId,
        bool activeOnly,
        IDeviceRepository deviceRepository,
        IForensicOperationsRepository opsRepository,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (actor.IsDevice || actor.Roles.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(siteId) && !actor.CanAccessSite(siteId.Trim()))
        {
            return null;
        }

        var devices = (await deviceRepository.ListAsync(
            siteId: siteId,
            allowedSiteIds: actor.AllowedSiteIds,
            allSites: actor.AllSitesAccess,
            assignedUserSid: ScopeAuthorizationService.CanViewAllWorkstations(actor) ? null : actor.UserSid,
            cancellationToken: cancellationToken))
            .ToDictionary(d => d.DeviceId);

        if (deviceId.HasValue && !devices.ContainsKey(deviceId.Value))
        {
            return null;
        }

        var ops = await opsRepository.ListOperationsAsync(
            siteId,
            deviceId,
            activeLockOnly: activeOnly ? true : null,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);

        var adapters = (await opsRepository.ListAdaptersAsync(cancellationToken))
            .ToDictionary(a => $"{a.ProductName}|{a.ProductVersion}|{a.AdapterSource}", StringComparer.OrdinalIgnoreCase);

        var result = new List<ForensicOperationDto>();
        foreach (var op in ops)
        {
            if (!devices.TryGetValue(op.DeviceId, out var dev) ||
                !ScopeAuthorizationService.CanViewForensicOperations(actor, dev.SiteId, dev.AssignedUserSid))
            {
                continue;
            }

            if (activeOnly && ForensicOperationPolicyEvaluator.IsTerminal(op.Status) && !op.ProtectionLockActive)
            {
                continue;
            }

            adapters.TryGetValue($"{op.ProductName}|{op.ProductVersion}|{op.AdapterSource}", out var adapter);
            result.Add(ToOperationDto(op, adapter, nowUtc));
        }

        return result.ToArray();
    }

    private static AdapterCapabilityDto ToAdapterDto(AdapterCapabilityRecord a) =>
        new(a.AdapterId, a.ProductName, a.ProductVersion, a.AdapterSource, a.SchemaVersion, a.SupportsConfirmedStatus, a.SupportsProgress, a.SupportsEta, a.PollingBudgetSeconds, a.IsApproved, a.UpdatedAtUtc);

    private static ForensicOperationDto ToOperationDto(
        ForensicOperationRecord op,
        AdapterCapabilityRecord? adapter,
        DateTimeOffset nowUtc)
    {
        var (effectiveStatus, isStale, isStalled, note) = ForensicOperationPolicyEvaluator.EvaluateLiveState(op, adapter, nowUtc);
        return new ForensicOperationDto(
            op.OperationId,
            op.DeviceId,
            op.SiteId,
            op.AdapterSource,
            op.ProductName,
            op.ProductVersion,
            op.OperationType.ToString(),
            effectiveStatus.ToString(),
            op.Confidence.ToString(),
            op.LastSequence,
            op.ProgressPercent,
            op.EtaSeconds,
            op.EtaMethodology,
            op.PhaseName,
            op.SafeErrorCategory,
            op.ProtectionLeaseId,
            op.ProtectionLockActive,
            isStale,
            isStalled,
            note,
            op.StartedAtUtc,
            op.LastUpdatedAtUtc,
            op.CompletedAtUtc);
    }

    private static Task AppendAuditAsync(
        IAuditRepository auditRepository,
        HttpContext context,
        string actorSid,
        string action,
        string objectType,
        string objectId,
        string result,
        string? siteId,
        DateTimeOffset nowUtc,
        object metadata,
        CancellationToken cancellationToken) =>
        auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actorSid,
                action,
                objectType,
                objectId,
                result,
                siteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(metadata)),
            cancellationToken);

    private static string BoundString(string value, int maxLength)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
