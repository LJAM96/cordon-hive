using System.Text.Json;
using System.Text.RegularExpressions;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Devices;
using Hive.Domain.Enrollment;
using Hive.Domain.Fleet;
using Hive.Domain.Identity;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;

namespace Hive.Server.Endpoints;

public static partial class FleetIntelligenceEndpoints
{
    private const int MaxHealthEventsPerBatch = 500;

    [GeneratedRegex(@"\b\d{6}(?:-\d{6}){7}\b", RegexOptions.CultureInvariant)]
    private static partial Regex RecoveryKeyPattern();

    public static RouteGroupBuilder MapFleetIntelligenceEndpoints(this RouteGroupBuilder api)
    {
        api.MapPut("/agent/hardware", UpsertAgentHardware)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPut("/agent/os", UpsertAgentOs)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/agent/health-events", IngestAgentHealthEvents)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapGet("/workstations/{id:guid}/hardware", GetWorkstationHardware)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/workstations/{id:guid}/os", GetWorkstationOs)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/workstations/{id:guid}/health", GetWorkstationHealth)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/os-policies", ListOsPolicies)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/os-policies", CreateOsPolicy)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/os-policies/{policyId:guid}/activate", ActivateOsPolicy)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/os-exceptions", CreateOsException)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/health-rules", ListHealthRules)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/health-rules", CreateHealthRule)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> UpsertAgentHardware(
        HardwareObservationRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IFleetIntelligenceRepository fleetRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var (device, error) = await ResolveActiveDeviceAsync(context, deviceRepository, cancellationToken);
        if (error is not null || device is null)
        {
            return error!;
        }

        if (request is null || request.BootId == Guid.Empty)
        {
            return HiveApiEndpoints.ValidationProblem("Hardware observation payload with valid BootId is required.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var changes = await fleetRepository.SaveHardwareObservationAsync(device.DeviceId, request, nowUtc, cancellationToken);

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                "DeviceHardwareUpdated",
                device.DeviceId,
                device.RowVersion,
                device.SiteId,
                device.AssignedUserSid,
                nowUtc),
            cancellationToken);

        return Results.Ok(new { recordedChanges = changes.Count });
    }

    private static async Task<IResult> UpsertAgentOs(
        OsObservationRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IFleetIntelligenceRepository fleetRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var (device, error) = await ResolveActiveDeviceAsync(context, deviceRepository, cancellationToken);
        if (error is not null || device is null)
        {
            return error!;
        }

        if (request is null || request.BootId == Guid.Empty)
        {
            return HiveApiEndpoints.ValidationProblem("OS observation payload with valid BootId is required.");
        }

        if (ContainsRecoveryKeyMaterial(request))
        {
            return HiveApiEndpoints.ValidationProblem("BitLocker recovery key material is prohibited in OS observations.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        await fleetRepository.SaveOsObservationAsync(device.DeviceId, request, nowUtc, cancellationToken);

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                "DeviceOsUpdated",
                device.DeviceId,
                device.RowVersion,
                device.SiteId,
                device.AssignedUserSid,
                nowUtc),
            cancellationToken);

        return Results.Ok(new { deviceId = device.DeviceId, receivedAtUtc = nowUtc });
    }

    private static async Task<IResult> IngestAgentHealthEvents(
        HealthEventBatchRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IFleetIntelligenceRepository fleetRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var (device, error) = await ResolveActiveDeviceAsync(context, deviceRepository, cancellationToken);
        if (error is not null || device is null)
        {
            return error!;
        }

        if (request is null || request.Events is null)
        {
            return HiveApiEndpoints.ValidationProblem("Health event batch payload and Events list are required.");
        }

        if (request.Events.Count > MaxHealthEventsPerBatch)
        {
            return HiveApiEndpoints.ValidationProblem($"Health event batch cannot exceed {MaxHealthEventsPerBatch} events.");
        }

        if (request.Events.Any(static e => e is null))
        {
            return HiveApiEndpoints.ValidationProblem("Events must not contain null entries.");
        }

        if (request.Events.Any(static e => string.Equals(e.Channel?.Trim(), "Security", StringComparison.OrdinalIgnoreCase)))
        {
            return HiveApiEndpoints.ValidationProblem("Security event log channel is prohibited and cannot be ingested.");
        }

        if (request.Events.Any(static e => string.IsNullOrWhiteSpace(e.Channel) || string.IsNullOrWhiteSpace(e.Provider)))
        {
            return HiveApiEndpoints.ValidationProblem("Each health event must specify Channel and Provider.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var ingestion = await fleetRepository.IngestHealthEventsAsync(device.DeviceId, request, nowUtc, cancellationToken);
        var state = await fleetRepository.GetHealthStateAsync(device.DeviceId, 200, nowUtc, cancellationToken);
        var rules = await fleetRepository.ListHealthRulesAsync(cancellationToken);
        var summary = EventHealthSanitizer.EvaluateHealthSummary(state.Events, rules, state.HasRecentLogGap, nowUtc);

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                "DeviceHealthUpdated",
                device.DeviceId,
                device.RowVersion,
                device.SiteId,
                device.AssignedUserSid,
                nowUtc),
            cancellationToken);

        return Results.Ok(new HealthEventBatchResponse(
            ingestion.Accepted,
            ingestion.Duplicates,
            summary.ActiveWarnings.Count));
    }

    private static async Task<IResult> GetWorkstationHardware(
        Guid id,
        int? maxChanges,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IFleetIntelligenceRepository fleetRepository,
        CancellationToken cancellationToken)
    {
        var (device, error) = await ResolveAuthorizedWorkstationAsync(id, context, deviceRepository, cancellationToken);
        if (error is not null || device is null)
        {
            return error!;
        }

        var state = await fleetRepository.GetHardwareAsync(id, maxChanges ?? 50, cancellationToken);
        return Results.Ok(new WorkstationHardwareResponse(
            device.DeviceId,
            device.Hostname,
            state.LatestObservation,
            state.RecentChanges));
    }

    private static async Task<IResult> GetWorkstationOs(
        Guid id,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IFleetIntelligenceRepository fleetRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var (device, error) = await ResolveAuthorizedWorkstationAsync(id, context, deviceRepository, cancellationToken);
        if (error is not null || device is null)
        {
            return error!;
        }

        var nowUtc = timeProvider.GetUtcNow();
        var osObs = await fleetRepository.GetOsObservationAsync(id, cancellationToken);
        var policies = await fleetRepository.ListOsPoliciesAsync(cancellationToken: cancellationToken);
        var exceptions = await fleetRepository.ListExceptionsForDeviceAsync(id, cancellationToken);

        var eval = WindowsOsPolicyEvaluator.Evaluate(
            device.SiteId,
            osObs?.Observation,
            policies,
            exceptions,
            nowUtc,
            WindowsBaseline.Current);

        return Results.Ok(new WorkstationOsResponse(
            device.DeviceId,
            device.Hostname,
            osObs?.Observation,
            eval.Status.ToString(),
            eval.Reason,
            eval.MatchedPolicyId,
            eval.ActiveExceptionId,
            nowUtc));
    }

    private static async Task<IResult> GetWorkstationHealth(
        Guid id,
        int? limit,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IFleetIntelligenceRepository fleetRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var (device, error) = await ResolveAuthorizedWorkstationAsync(id, context, deviceRepository, cancellationToken);
        if (error is not null || device is null)
        {
            return error!;
        }

        var nowUtc = timeProvider.GetUtcNow();
        var state = await fleetRepository.GetHealthStateAsync(id, limit ?? 100, nowUtc, cancellationToken);
        var rules = await fleetRepository.ListHealthRulesAsync(cancellationToken);
        var summary = EventHealthSanitizer.EvaluateHealthSummary(state.Events, rules, state.HasRecentLogGap, nowUtc);

        var eventDtos = state.Events
            .Select(static e => new SanitizedHealthEventDto(
                e.Channel,
                e.Provider,
                e.EventId,
                e.Level,
                e.Category,
                e.SanitisedReason,
                e.RecordId,
                e.ChannelGeneration,
                e.OccurredAtUtc,
                e.OccurrenceCount))
            .ToArray();

        return Results.Ok(new WorkstationHealthResponse(
            device.DeviceId,
            device.Hostname,
            summary.OverallHealthStatus,
            state.HasRecentLogGap,
            eventDtos,
            summary.ActiveWarnings));
    }

    private static async Task<IResult> ListOsPolicies(
        string? siteId,
        HttpContext context,
        IFleetIntelligenceRepository fleetRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewFleetCompliance(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view Windows OS policies.");
        }

        var trimmedSite = string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim();
        if (trimmedSite is not null &&
            !string.Equals(trimmedSite, "*", StringComparison.Ordinal) &&
            !actor.CanAccessSite(trimmedSite))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized for the requested site.");
        }

        var policies = await fleetRepository.ListOsPoliciesAsync(trimmedSite, cancellationToken);
        var visible = actor.AllSitesAccess
            ? policies
            : policies
                .Where(p => string.Equals(p.ScopeSiteId, "*", StringComparison.Ordinal) || actor.CanAccessSite(p.ScopeSiteId))
                .ToArray();

        return Results.Ok(visible.Select(ToPolicyDto).ToArray());
    }

    private static async Task<IResult> CreateOsPolicy(
        CreateOsPolicyRequest? request,
        HttpContext context,
        IFleetIntelligenceRepository fleetRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null ||
            string.IsNullOrWhiteSpace(request.Name) ||
            string.IsNullOrWhiteSpace(request.ScopeSiteId))
        {
            return HiveApiEndpoints.ValidationProblem("Name and ScopeSiteId are required.");
        }

        var scopeSiteId = request.ScopeSiteId.Trim();
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageFleetPolicies(actor, scopeSiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage OS policies for this site.");
        }

        if (request.MinBuildNumber <= 0 || request.MinUbr < 0)
        {
            return HiveApiEndpoints.ValidationProblem("MinBuildNumber must be positive and MinUbr must be non-negative.");
        }

        if (request.MaxBuildNumber is int maxBuild)
        {
            if (maxBuild <= 0 || (request.MaxUbr is int maxUbrVal && maxUbrVal < 0))
            {
                return HiveApiEndpoints.ValidationProblem("MaxBuildNumber must be positive and MaxUbr must be non-negative.");
            }

            if (WindowsOsPolicyEvaluator.CompareBuildAndUbr(
                    request.MinBuildNumber,
                    request.MinUbr,
                    maxBuild,
                    request.MaxUbr ?? int.MaxValue) > 0)
            {
                return HiveApiEndpoints.ValidationProblem("Minimum Build/UBR cannot exceed maximum Build/UBR.");
            }
        }

        if (request.EffectiveUntilUtc.HasValue && request.EffectiveUntilUtc.Value <= request.EffectiveFromUtc)
        {
            return HiveApiEndpoints.ValidationProblem("EffectiveUntilUtc must be later than EffectiveFromUtc.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var requiredKbs = (request.RequiredKbs ?? Array.Empty<string>())
            .Where(static k => !string.IsNullOrWhiteSpace(k))
            .Select(static k => k.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var policy = new OsPolicy(
            Guid.NewGuid(),
            request.Name.Trim(),
            scopeSiteId,
            string.IsNullOrWhiteSpace(request.TargetEdition) ? null : request.TargetEdition.Trim(),
            string.IsNullOrWhiteSpace(request.TargetArchitecture) ? null : request.TargetArchitecture.Trim(),
            request.MinBuildNumber,
            request.MinUbr,
            request.MaxBuildNumber,
            request.MaxUbr,
            requiredKbs,
            OsPolicyState.Draft,
            Revision: 1,
            request.EffectiveFromUtc,
            request.EffectiveUntilUtc,
            actor.UserSid,
            nowUtc);

        await fleetRepository.CreateOsPolicyAsync(policy, cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "OsPolicyCreated",
                "OsPolicy",
                policy.PolicyId.ToString("D"),
                "Success",
                string.Equals(policy.ScopeSiteId, "*", StringComparison.Ordinal) ? null : policy.ScopeSiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    name = policy.Name,
                    scopeSiteId = policy.ScopeSiteId,
                    minBuild = policy.MinBuildNumber,
                    minUbr = policy.MinUbr
                })),
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/os-policies/{policy.PolicyId:D}",
            ToPolicyDto(policy));
    }

    private static async Task<IResult> ActivateOsPolicy(
        Guid policyId,
        HttpContext context,
        IFleetIntelligenceRepository fleetRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await fleetRepository.GetOsPolicyByIdAsync(policyId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "OS policy not found",
                $"OS policy '{policyId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageFleetPolicies(actor, existing.ScopeSiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to activate OS policies for this site.");
        }

        var activated = await fleetRepository.ActivateOsPolicyAsync(policyId, cancellationToken) ?? existing;
        var nowUtc = timeProvider.GetUtcNow();

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "OsPolicyActivated",
                "OsPolicy",
                activated.PolicyId.ToString("D"),
                "Success",
                string.Equals(activated.ScopeSiteId, "*", StringComparison.Ordinal) ? null : activated.ScopeSiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    name = activated.Name,
                    scopeSiteId = activated.ScopeSiteId,
                    state = activated.State.ToString()
                })),
            cancellationToken);

        return Results.Ok(ToPolicyDto(activated));
    }

    private static async Task<IResult> CreateOsException(
        CreateOsExceptionRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IFleetIntelligenceRepository fleetRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null ||
            request.DeviceId == Guid.Empty ||
            request.PolicyId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("DeviceId, PolicyId, and Reason are required.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (request.ExpiresAtUtc <= nowUtc)
        {
            return HiveApiEndpoints.ValidationProblem("ExpiresAtUtc must be in the future.");
        }

        var device = await deviceRepository.GetByIdAsync(request.DeviceId, cancellationToken);
        if (device is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Workstation not found",
                $"Workstation '{request.DeviceId}' was not found.");
        }

        var policy = await fleetRepository.GetOsPolicyByIdAsync(request.PolicyId, cancellationToken);
        if (policy is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "OS policy not found",
                $"OS policy '{request.PolicyId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageFleetPolicies(actor, device.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to grant OS exceptions for this site.");
        }

        var exception = new OsPolicyException(
            Guid.NewGuid(),
            device.DeviceId,
            policy.PolicyId,
            request.Reason.Trim(),
            actor.UserSid,
            nowUtc,
            request.ExpiresAtUtc);

        await fleetRepository.CreateOsExceptionAsync(exception, cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "OsExceptionCreated",
                "OsException",
                exception.ExceptionId.ToString("D"),
                "Success",
                device.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    deviceId = device.DeviceId,
                    policyId = policy.PolicyId,
                    expiresAtUtc = exception.ExpiresAtUtc
                })),
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/os-exceptions/{exception.ExceptionId:D}",
            ToExceptionDto(exception));
    }

    private static async Task<IResult> ListHealthRules(
        HttpContext context,
        IFleetIntelligenceRepository fleetRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageFleetPolicies(actor, "*"))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view health rules.");
        }

        var rules = await fleetRepository.ListHealthRulesAsync(cancellationToken);
        return Results.Ok(rules.Select(ToHealthRuleDto).ToArray());
    }

    private static async Task<IResult> CreateHealthRule(
        CreateHealthRuleRequest? request,
        HttpContext context,
        IFleetIntelligenceRepository fleetRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageFleetPolicies(actor, "*"))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage health rules.");
        }

        if (request is null ||
            string.IsNullOrWhiteSpace(request.Channel) ||
            string.IsNullOrWhiteSpace(request.Provider) ||
            string.IsNullOrWhiteSpace(request.Category) ||
            string.IsNullOrWhiteSpace(request.Severity))
        {
            return HiveApiEndpoints.ValidationProblem("Channel, Provider, Category, and Severity are required.");
        }

        if (!EventHealthSanitizer.IsChannelAllowed(request.Channel))
        {
            return HiveApiEndpoints.ValidationProblem($"Event log channel '{request.Channel.Trim()}' is not permitted.");
        }

        if (request.EventId < 0 || request.WindowMinutes < 1 || request.ThresholdCount < 1)
        {
            return HiveApiEndpoints.ValidationProblem("EventId must be non-negative, and WindowMinutes and ThresholdCount must be at least 1.");
        }

        var normalizedSeverity = request.Severity.Trim();
        if (!string.Equals(normalizedSeverity, "Warning", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(normalizedSeverity, "Critical", StringComparison.OrdinalIgnoreCase))
        {
            return HiveApiEndpoints.ValidationProblem("Severity must be 'Warning' or 'Critical'.");
        }

        normalizedSeverity = string.Equals(normalizedSeverity, "Critical", StringComparison.OrdinalIgnoreCase)
            ? "Critical"
            : "Warning";

        var rule = new HealthRule(
            Guid.NewGuid(),
            request.Channel.Trim(),
            request.Provider.Trim(),
            request.EventId,
            request.Category.Trim(),
            normalizedSeverity,
            request.WindowMinutes,
            request.ThresholdCount,
            request.IsEnabled);

        await fleetRepository.CreateHealthRuleAsync(rule, cancellationToken);

        var nowUtc = timeProvider.GetUtcNow();
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "HealthRuleCreated",
                "HealthRule",
                rule.RuleId.ToString("D"),
                "Success",
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    channel = rule.Channel,
                    provider = rule.Provider,
                    eventId = rule.EventId,
                    severity = rule.Severity,
                    thresholdCount = rule.ThresholdCount,
                    windowMinutes = rule.WindowMinutes
                })),
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/health-rules/{rule.RuleId:D}",
            ToHealthRuleDto(rule));
    }

    private static async Task<(Device? Device, IResult? Error)> ResolveActiveDeviceAsync(
        HttpContext context,
        IDeviceRepository deviceRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return (null, HiveApiEndpoints.ForbiddenProblem("Valid device certificate authentication is required."));
        }

        var existing = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (existing is null || existing.EnrollmentState != EnrollmentState.Active)
        {
            return (null, HiveApiEndpoints.ForbiddenProblem("Device is not active."));
        }

        return (existing, null);
    }

    private static async Task<(Device? Device, IResult? Error)> ResolveAuthorizedWorkstationAsync(
        Guid id,
        HttpContext context,
        IDeviceRepository deviceRepository,
        CancellationToken cancellationToken)
    {
        var device = await deviceRepository.GetByIdAsync(id, cancellationToken);
        if (device is null)
        {
            return (null, HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Workstation not found",
                $"Workstation '{id}' was not found."));
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewWorkstation(actor, device.SiteId, device.AssignedUserSid))
        {
            return (null, HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view this workstation."));
        }

        return (device, null);
    }

    private static bool ContainsRecoveryKeyMaterial(OsObservationRequest obs)
    {
        if (HasRecoveryKey(obs.BitLockerStatus) ||
            HasRecoveryKey(obs.Edition) ||
            HasRecoveryKey(obs.Architecture) ||
            HasRecoveryKey(obs.DisplayVersion) ||
            HasRecoveryKey(obs.Source) ||
            HasRecoveryKey(obs.Confidence))
        {
            return true;
        }

        return obs.ObservedKbs is not null && obs.ObservedKbs.Any(HasRecoveryKey);
    }

    private static bool HasRecoveryKey(string? value) =>
        !string.IsNullOrWhiteSpace(value) && RecoveryKeyPattern().IsMatch(value);

    private static OsPolicyDto ToPolicyDto(OsPolicy p) =>
        new(
            p.PolicyId,
            p.Name,
            p.ScopeSiteId,
            p.TargetEdition,
            p.TargetArchitecture,
            p.MinBuildNumber,
            p.MinUbr,
            p.MaxBuildNumber,
            p.MaxUbr,
            p.RequiredKbs,
            p.State.ToString(),
            p.Revision,
            p.EffectiveFromUtc,
            p.EffectiveUntilUtc,
            p.CreatedBySid,
            p.CreatedAtUtc);

    private static OsExceptionDto ToExceptionDto(OsPolicyException e) =>
        new(
            e.ExceptionId,
            e.DeviceId,
            e.PolicyId,
            e.Reason,
            e.ApprovedBySid,
            e.CreatedAtUtc,
            e.ExpiresAtUtc);

    private static HealthRuleDto ToHealthRuleDto(HealthRule r) =>
        new(
            r.RuleId,
            r.Channel,
            r.Provider,
            r.EventId,
            r.Category,
            r.Severity,
            r.WindowMinutes,
            r.ThresholdCount,
            r.IsEnabled);
}
