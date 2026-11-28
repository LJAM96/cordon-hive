using System.Text.Json;
using System.Text.RegularExpressions;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Identity;
using Hive.Domain.RemoteAccess;
using Hive.Domain.Telemetry;
using Hive.Infrastructure.Repositories;
using Hive.Notifications;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Hive.Server.Services;

namespace Hive.Server.Endpoints;

public static partial class ExtensionsEndpoints
{
    public const string PublisherApiKeyHeader = "X-Cordon-Publisher-Key";

    public static RouteGroupBuilder MapExtensionsEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/publishers/notifications", PublishExternalNotification)
            .AllowAnonymous();

        api.MapGet("/publishers", ListRegisteredPublishers)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/workstations/{id:guid}/history", GetWorkstationHistory)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/workstations/{id:guid}/remote-assistance", RequestRemoteAssistance)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> PublishExternalNotification(
        PublisherPublishRequest? request,
        HttpContext context,
        PublisherRegistryService publisherRegistry,
        INotificationPublisherContract publisherContract,
        IDeviceRepository deviceRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var nowUtc = timeProvider.GetUtcNow();
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);

        var rawApiKey = context.Request.Headers.TryGetValue(PublisherApiKeyHeader, out var headerValues)
            ? headerValues.FirstOrDefault()
            : null;

        var registration = publisherRegistry.Authenticate(rawApiKey);
        if (registration is null || !registration.IsEnabled)
        {
            var reason = string.IsNullOrWhiteSpace(rawApiKey)
                ? "missing_api_key"
                : registration is null
                    ? "invalid_api_key"
                    : "publisher_disabled";

            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "Publisher",
                    registration?.SourceId ?? "anonymous",
                    "PublisherAuthFailed",
                    "Publisher",
                    registration?.SourceId ?? "unknown",
                    "Denied",
                    null,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(new { reason })),
                cancellationToken);

            return HiveApiEndpoints.Problem(
                StatusCodes.Status401Unauthorized,
                "Publisher authentication failed",
                "A valid, enabled publisher API key is required.");
        }

        if (request is null)
        {
            return HiveApiEndpoints.ValidationProblem("Request body is required.");
        }

        if (!Enum.TryParse<NotificationType>(request.Type?.Trim(), ignoreCase: true, out var notificationType) ||
            !Enum.IsDefined(notificationType))
        {
            return HiveApiEndpoints.ValidationProblem("Invalid notification Type.");
        }

        if (!Enum.TryParse<NotificationPriority>(request.Priority?.Trim(), ignoreCase: true, out var priority) ||
            !Enum.IsDefined(priority))
        {
            return HiveApiEndpoints.ValidationProblem("Invalid notification Priority.");
        }

        if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.SafeSummary))
        {
            return HiveApiEndpoints.ValidationProblem("Title and SafeSummary are required.");
        }

        if (!Enum.TryParse<NotificationTargetType>(request.TargetType?.Trim(), ignoreCase: true, out var targetType) ||
            !Enum.IsDefined(targetType))
        {
            return HiveApiEndpoints.ValidationProblem("TargetType must be User, Device, Site, or AllUsers.");
        }

        var trimmedTargetKey = request.TargetKey?.Trim() ?? string.Empty;
        if (targetType != NotificationTargetType.AllUsers && string.IsNullOrWhiteSpace(trimmedTargetKey))
        {
            return HiveApiEndpoints.ValidationProblem($"TargetKey is required for TargetType '{targetType}'.");
        }

        string? targetSiteId = null;
        if (targetType == NotificationTargetType.Site)
        {
            targetSiteId = trimmedTargetKey;
        }
        else if (targetType == NotificationTargetType.Device)
        {
            var rawGuid = trimmedTargetKey.StartsWith("device:", StringComparison.OrdinalIgnoreCase)
                ? trimmedTargetKey[7..].Trim()
                : trimmedTargetKey;
            if (!Guid.TryParse(rawGuid, out var deviceGuid))
            {
                return HiveApiEndpoints.ValidationProblem($"Invalid device target GUID '{request.TargetKey}'.");
            }

            var device = await deviceRepository.GetByIdAsync(deviceGuid, cancellationToken);
            if (device is null)
            {
                return HiveApiEndpoints.Problem(
                    StatusCodes.Status404NotFound,
                    "Workstation not found",
                    $"Workstation '{deviceGuid}' was not found.");
            }

            targetSiteId = device.SiteId;
            trimmedTargetKey = deviceGuid.ToString("D");
        }

        if (!NotificationPublisherValidator.ValidatePublishAuthorization(
                registration,
                notificationType,
                targetSiteId,
                out var reasonCode))
        {
            await auditRepository.AppendAsync(
                AuditEvent.Create(
                    "Publisher",
                    registration.SourceId,
                    "PublisherPublishDenied",
                    "Notification",
                    trimmedTargetKey.Length > 0 ? trimmedTargetKey : targetType.ToString(),
                    "Denied",
                    targetSiteId,
                    correlationId,
                    nowUtc,
                    JsonSerializer.Serialize(new
                    {
                        type = notificationType.ToString(),
                        targetType = targetType.ToString(),
                        targetKey = trimmedTargetKey,
                        reasonCode
                    })),
                cancellationToken);

            return HiveApiEndpoints.ForbiddenProblem(
                $"Publisher '{registration.SourceId}' is not authorized to publish this notification ({reasonCode}).");
        }

        var safeSummary = string.Equals(
                registration.SourceId,
                CordonAlertNotificationAdapter.CordonAlertSourceId,
                StringComparison.OrdinalIgnoreCase)
            ? CordonAlertNotificationAdapter.SanitizeSummary(request.SafeSummary)
            : request.SafeSummary.Trim();

        var effectiveCorrelationId = string.IsNullOrWhiteSpace(request.CorrelationId)
            ? correlationId
            : request.CorrelationId.Trim();

        Guid notificationId;
        try
        {
            notificationId = await publisherContract.PublishAsync(
                new PublishNotificationRequest(
                    registration.SourceId,
                    notificationType,
                    priority,
                    request.Title.Trim(),
                    safeSummary,
                    effectiveCorrelationId,
                    targetType.ToString(),
                    trimmedTargetKey,
                    request.DueAtUtc),
                cancellationToken);
        }
        catch (ArgumentException ex)
        {
            return HiveApiEndpoints.ValidationProblem(ex.Message);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "Publisher",
                registration.SourceId,
                "PublisherNotificationPublished",
                "Notification",
                notificationId.ToString("D"),
                "Success",
                targetSiteId,
                correlationId,
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    type = notificationType.ToString(),
                    priority = priority.ToString(),
                    targetType = targetType.ToString(),
                    targetKey = trimmedTargetKey,
                    correlationId = effectiveCorrelationId
                })),
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/notifications/{notificationId:D}",
            new PublisherPublishResponse(notificationId, registration.SourceId, nowUtc));
    }

    private static IResult ListRegisteredPublishers(
        HttpContext context,
        PublisherRegistryService publisherRegistry)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewOperationalHealth(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view registered notification publishers.");
        }

        var dtos = publisherRegistry.ListRegistrations()
            .Select(r => new RegisteredPublisherDto(
                r.SourceId,
                r.DisplayName,
                r.AllowedTypes.Select(t => t.ToString()).OrderBy(t => t, StringComparer.Ordinal).ToArray(),
                r.AllowedSiteIds.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
                r.AllSitesAccess,
                r.IsEnabled))
            .ToArray();

        return Results.Ok(dtos);
    }

    private static async Task<IResult> GetWorkstationHistory(
        Guid id,
        int? hours,
        int? bucketMinutes,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ITelemetryRepository telemetryRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var device = await deviceRepository.GetByIdAsync(id, cancellationToken);
        if (device is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Workstation not found",
                $"Workstation '{id}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewWorkstation(actor, device.SiteId, device.AssignedUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view workstation history.");
        }

        var rangeHours = Math.Clamp(hours ?? 24, 1, 168);
        var safeBucketMinutes = Math.Clamp(bucketMinutes ?? 60, 1, 1440);
        var nowUtc = timeProvider.GetUtcNow();
        var windowEndUtc = nowUtc;
        var windowStartUtc = nowUtc.AddHours(-rangeHours);

        var snapshot = await telemetryRepository.GetLatestTelemetryAsync(id, 500, cancellationToken);
        var buckets = TelemetryHistoryAggregator.AggregateBuckets(
                snapshot.Samples,
                windowStartUtc,
                windowEndUtc,
                TimeSpan.FromMinutes(safeBucketMinutes))
            .Select(b => new TelemetryTrendBucketDto(
                b.BucketStartUtc,
                b.AvgCpuPercent,
                b.MaxCpuPercent,
                b.AvgMemoryUsedPercent,
                b.MaxMemoryUsedPercent,
                b.AvgDiskActivePercent,
                b.SampleCount))
            .ToArray();

        var deviceObjectId = id.ToString("D");
        var siteFilter = new HashSet<string>([device.SiteId], StringComparer.OrdinalIgnoreCase);
        var deviceAuditEvents = new List<AuditEventDto>();
        const int maxAuditEvents = 50;
        var page = 1;

        while (deviceAuditEvents.Count < maxAuditEvents && page <= 10)
        {
            var (items, totalCount) = await auditRepository.QueryAsync(
                page: page,
                pageSize: 200,
                siteId: device.SiteId,
                allowedSiteIds: siteFilter,
                allSites: false,
                cancellationToken: cancellationToken);

            foreach (var evt in items)
            {
                if (!string.Equals(evt.ObjectId, deviceObjectId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                deviceAuditEvents.Add(new AuditEventDto(
                    evt.EventId,
                    evt.ActorType,
                    evt.ActorId,
                    evt.Action,
                    evt.ObjectType,
                    evt.ObjectId,
                    evt.Result,
                    evt.SiteId,
                    evt.CorrelationId,
                    evt.OccurredAtUtc,
                    evt.SummaryJson));

                if (deviceAuditEvents.Count >= maxAuditEvents)
                {
                    break;
                }
            }

            if (items.Count == 0 || page * 200 >= totalCount)
            {
                break;
            }

            page++;
        }

        return Results.Ok(new WorkstationHistoryResponse(
            device.DeviceId,
            device.Hostname,
            rangeHours,
            safeBucketMinutes,
            buckets,
            deviceAuditEvents));
    }

    private static async Task<IResult> RequestRemoteAssistance(
        Guid id,
        RemoteAssistanceOfferRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var device = await deviceRepository.GetByIdAsync(id, cancellationToken);
        if (device is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Workstation not found",
                $"Workstation '{id}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanRequestRdp(actor, device.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to request remote assistance for this workstation.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Reason is required.");
        }

        if (!IsValidRfc1123Hostname(device.Hostname))
        {
            return HiveApiEndpoints.ValidationProblem("Workstation hostname failed RFC-1123 validation.");
        }

        var safeHostname = device.Hostname.Trim();
        var sessions = await deviceRepository.GetSessionsAsync(id, cancellationToken);
        var nowUtc = timeProvider.GetUtcNow();
        var evaluation = RemoteAssistancePolicyEvaluator.Evaluate(device, sessions, request.RequireUserConsent, nowUtc);

        var sessionId = Guid.NewGuid();
        var reason = request.Reason.Trim();
        var invitationCommand = evaluation.Allowed ? $"msra.exe /offerra {safeHostname}" : null;
        var expiresAtUtc = evaluation.Allowed ? nowUtc.AddMinutes(5) : nowUtc;

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "RemoteAssistanceRequested",
                "Device",
                device.DeviceId.ToString("D"),
                evaluation.Allowed ? "Allowed" : "Denied",
                device.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    sessionId,
                    reason,
                    mode = evaluation.Mode,
                    requireUserConsent = request.RequireUserConsent,
                    allowed = evaluation.Allowed,
                    denyReason = evaluation.DenyReason
                })),
            cancellationToken);

        return Results.Ok(new RemoteAssistanceOfferResponse(
            sessionId,
            device.DeviceId,
            safeHostname,
            evaluation.Mode,
            evaluation.Allowed,
            evaluation.DenyReason,
            invitationCommand,
            expiresAtUtc,
            evaluation.Warnings));
    }

    private static bool IsValidRfc1123Hostname(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname))
        {
            return false;
        }

        var trimmed = hostname.Trim();
        if (trimmed.Length > 253 || !RdpPolicyEvaluator.IsValidSafeHostname(trimmed))
        {
            return false;
        }

        return Rfc1123HostnameRegex().IsMatch(trimmed);
    }

    [GeneratedRegex(@"^(?=.{1,253}$)(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$", RegexOptions.CultureInvariant)]
    private static partial Regex Rfc1123HostnameRegex();
}
