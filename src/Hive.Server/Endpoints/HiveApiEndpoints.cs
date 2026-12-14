using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Devices;
using Hive.Domain.Enrollment;
using Hive.Domain.Identity;
using Hive.Domain.Telemetry;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Microsoft.Extensions.Options;

namespace Hive.Server.Endpoints;

public sealed class EnrollmentOptions
{
    public const string SectionName = "Enrollment";

    public bool? RequireProofOfPossession { get; set; }

    public bool IsProofOfPossessionRequired(IHostEnvironment environment) =>
        RequireProofOfPossession ?? environment.IsProduction();

    /// <summary>
    /// Optional shared lab enrollment key (lab deployments only; off when empty). An agent presenting this key
    /// as its enrollment token is enrolled into <see cref="LabEnrollmentSiteId"/> exactly as if an administrator had
    /// minted a single-use token for it, so one installer can enroll every lab PC. Anyone holding the key can
    /// enroll a device: rotate it to cut off old installers. Must be at least 32 characters.
    /// </summary>
    public string? LabEnrollmentKey { get; set; }

    public string? LabEnrollmentSiteId { get; set; }

    public bool IsLabEnrollmentKey(string presentedToken)
    {
        if (string.IsNullOrEmpty(LabEnrollmentKey) || LabEnrollmentKey.Length < MinimumLabKeyLength ||
            string.IsNullOrWhiteSpace(LabEnrollmentSiteId))
        {
            return false;
        }

        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(presentedToken)),
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(LabEnrollmentKey)));
    }

    public const int MinimumLabKeyLength = 32;
}

public static class HiveApiEndpoints
{
    public static IEndpointRouteBuilder MapHiveEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/health", (TimeProvider timeProvider) =>
                Results.Ok(new
                {
                    status = "Healthy",
                    utc = timeProvider.GetUtcNow()
                }))
            .AllowAnonymous();

        var api = endpoints.MapGroup(ProtocolConstants.ApiPrefix);

        api.MapGet("/me", GetMe)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/enrollment-tokens", CreateEnrollmentToken)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/devices/enroll", EnrollDevice)
            .AllowAnonymous();

        api.MapPost("/agent/heartbeat", RecordHeartbeat)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapPost("/agent/metrics", IngestMetricsBatch)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapGet("/me/workstations", GetMyWorkstations)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/workstations", GetWorkstations)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/workstations/{id:guid}", GetWorkstationById)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/workstations/{id:guid}/telemetry", GetWorkstationTelemetry)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPatch("/workstations/{id:guid}/assignment", UpdateWorkstationAssignment)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/workstations/{id:guid}/revoke", RevokeWorkstation)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/audit", GetAuditEvents)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapAuthAndUserEndpoints();
        api.MapUpdateFeedEndpoints();
        api.MapSoftwareEndpoints();
        api.MapSoftwareUpdateEndpoints();
        api.MapSoftwareCatalogueEndpoints();
        api.MapNotificationEndpoints();
        api.MapRemoteAccessEndpoints();
        api.MapDeploymentEndpoints();
        api.MapExtensionsEndpoints();
        api.MapFleetIntelligenceEndpoints();
        api.MapComponentLifecycleEndpoints();
        api.MapPowerEndpoints();
        api.MapDeviceIdentityEndpoints();
        api.MapAssetEndpoints();
        api.MapSupportEndpoints();
        api.MapLaboratoryMapEndpoints();
        api.MapResilienceEndpoints();
        api.MapHighAvailabilityEndpoints();
        api.MapSoftwareCentreEndpoints();
        api.MapQualityAssuranceEndpoints();
        api.MapBenchmarkEndpoints();
        endpoints.MapOperationsEndpoints();

        return endpoints;
    }

    private static IResult GetMe(HttpContext context)
    {
        var actor = context.User.ToActorIdentity();
        var response = new MeResponse(
            actor.UserSid,
            actor.DisplayName,
            actor.Roles.Select(r => r.ToString()).OrderBy(r => r, StringComparer.Ordinal).ToArray(),
            actor.AllowedSiteIds.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
            actor.AllSitesAccess,
            actor.WindowsSid);

        return Results.Ok(response);
    }

    private static async Task<IResult> CreateEnrollmentToken(
        CreateEnrollmentTokenRequest request,
        HttpContext context,
        IEnrollmentTokenRepository tokenRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SiteId))
        {
            return ValidationProblem("SiteId is required.");
        }

        if (request.TtlMinutes is < 1 or > 1440)
        {
            return ValidationProblem("TtlMinutes must be between 1 and 1440.");
        }

        var actor = context.User.ToActorIdentity();
        var siteId = request.SiteId.Trim();
        if (!ScopeAuthorizationService.CanCreateEnrollmentToken(actor, siteId))
        {
            return ForbiddenProblem("Caller does not have Administrator permissions for the target site.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var rawToken = EnrollmentTokenHasher.GenerateRawToken();
        var tokenHash = EnrollmentTokenHasher.ComputeSha256Hex(rawToken);
        var token = new EnrollmentToken(
            Guid.NewGuid(),
            tokenHash,
            siteId,
            actor.UserSid,
            nowUtc,
            nowUtc.AddMinutes(request.TtlMinutes),
            null,
            null);

        await tokenRepository.CreateAsync(token, cancellationToken);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "EnrollmentTokenCreated",
                "EnrollmentToken",
                token.TokenId.ToString("D"),
                "Success",
                token.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new { ttlMinutes = request.TtlMinutes })),
            cancellationToken);

        var response = new CreateEnrollmentTokenResponse(
            token.TokenId,
            rawToken,
            token.SiteId,
            token.ExpiresAtUtc);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/enrollment-tokens/{token.TokenId:D}", response);
    }

    private static async Task<IResult> EnrollDevice(
        EnrollDeviceRequest request,
        HttpContext context,
        IEnrollmentTokenRepository tokenRepository,
        IAuditRepository auditRepository,
        IOutboxRepository outboxRepository,
        IOptions<EnrollmentOptions> enrollmentOptions,
        IHostEnvironment hostEnvironment,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Token) ||
            string.IsNullOrWhiteSpace(request.Hostname) ||
            string.IsNullOrWhiteSpace(request.CertificateThumbprint) ||
            string.IsNullOrWhiteSpace(request.AgentVersion))
        {
            return ValidationProblem("Token, Hostname, CertificateThumbprint, and AgentVersion are required.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var tokenHash = EnrollmentTokenHasher.ComputeSha256Hex(request.Token);
        var requirePoP = enrollmentOptions.Value.IsProofOfPossessionRequired(hostEnvironment);
        var hasPoPInput = !string.IsNullOrWhiteSpace(request.CertificatePem) ||
                          !string.IsNullOrWhiteSpace(request.ProofOfPossessionSignatureBase64);

        if (requirePoP || hasPoPInput)
        {
            if (!EnrollmentProofOfPossession.Verify(
                    request.CertificatePem,
                    request.ProofOfPossessionSignatureBase64,
                    request.CertificateThumbprint,
                    tokenHash,
                    request.Hostname,
                    nowUtc,
                    out var reasonCode))
            {
                var tokenRecord = await tokenRepository.GetByHashAsync(tokenHash, cancellationToken);
                await auditRepository.AppendAsync(
                    AuditEvent.Create(
                        "Device",
                        request.Hostname.Trim(),
                        "DeviceEnrollmentPoPFailed",
                        "Device",
                        request.CertificateThumbprint.Trim(),
                        "Denied",
                        tokenRecord?.SiteId,
                        CorrelationIdMiddleware.GetCorrelationId(context),
                        nowUtc,
                        JsonSerializer.Serialize(new
                        {
                            hostname = request.Hostname.Trim(),
                            thumbprint = request.CertificateThumbprint.Trim(),
                            reasonCode
                        })),
                    cancellationToken);

                return Problem(
                    StatusCodes.Status401Unauthorized,
                    "Enrollment proof-of-possession failed",
                    $"Certificate proof-of-possession verification failed ({reasonCode}).");
            }
        }

        var redeemHash = tokenHash;
        var options = enrollmentOptions.Value;
        if (options.IsLabEnrollmentKey(request.Token))
        {
            // Shared lab key: mint a one-off token for the lab site and redeem it in the same request, so the
            // normal single-use enrollment path (duplicate checks, outbox, audit) applies unchanged.
            var labToken = new EnrollmentToken(
                Guid.NewGuid(),
                EnrollmentTokenHasher.ComputeSha256Hex(EnrollmentTokenHasher.GenerateRawToken()),
                options.LabEnrollmentSiteId!.Trim(),
                "lab-enrollment-key",
                nowUtc,
                nowUtc.AddMinutes(1),
                null,
                null);
            await tokenRepository.CreateAsync(labToken, cancellationToken);
            redeemHash = labToken.TokenHashSha256;
        }

        var result = await tokenRepository.RedeemAndEnrollAsync(
            redeemHash,
            request.Hostname,
            request.CertificateThumbprint,
            request.AssetNumber,
            request.AgentVersion,
            nowUtc,
            cancellationToken);

        if (result.Status != EnrollmentStatus.Success || result.Device is null)
        {
            return result.Status switch
            {
                EnrollmentStatus.InvalidOrUnknownToken => Problem(StatusCodes.Status401Unauthorized, "Invalid enrollment token", result.ErrorMessage),
                EnrollmentStatus.TokenExpired => Problem(StatusCodes.Status422UnprocessableEntity, "Enrollment token expired", result.ErrorMessage),
                EnrollmentStatus.TokenAlreadyRedeemed => Problem(StatusCodes.Status422UnprocessableEntity, "Enrollment token already redeemed", result.ErrorMessage),
                EnrollmentStatus.DuplicateAssetNumber => Problem(StatusCodes.Status409Conflict, "Duplicate asset number", result.ErrorMessage),
                EnrollmentStatus.DuplicateCertificateThumbprint => Problem(StatusCodes.Status409Conflict, "Duplicate certificate thumbprint", result.ErrorMessage),
                _ => Problem(StatusCodes.Status400BadRequest, "Enrollment failed", result.ErrorMessage)
            };
        }

        var device = result.Device;
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "Device",
                device.DeviceId.ToString("D"),
                "DeviceEnrolled",
                "Device",
                device.DeviceId.ToString("D"),
                "Success",
                device.SiteId,
                correlationId,
                nowUtc,
                JsonSerializer.Serialize(new { hostname = device.Hostname, assetNumber = device.AssetNumber })),
            cancellationToken);

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                "DeviceEnrolled",
                device.DeviceId,
                device.RowVersion,
                device.SiteId,
                null,
                nowUtc),
            cancellationToken);

        var response = new EnrollDeviceResponse(
            device.DeviceId,
            device.SiteId,
            device.PolicyRevision,
            device.EnrolledAtUtc);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/workstations/{device.DeviceId:D}", response);
    }

    private static async Task<IResult> RecordHeartbeat(
        HeartbeatRequest request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IPowerRepository powerRepository,
        IAuditRepository auditRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return ForbiddenProblem("Valid device certificate authentication is required.");
        }

        var existing = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (existing is null || existing.EnrollmentState != EnrollmentState.Active)
        {
            return ForbiddenProblem("Device is not active.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var sessions = (request.Sessions ?? Array.Empty<ObservedSessionDto>())
            .Select(s => new DeviceSession(
                deviceId,
                request.BootId,
                s.SessionId,
                s.UserSid,
                s.SessionState,
                s.ObservedAtUtc))
            .ToArray();

        var updated = await deviceRepository.RecordHeartbeatAsync(
            deviceId,
            request.BootId,
            request.AgentVersion,
            request.Hostname,
            sessions,
            nowUtc,
            cancellationToken,
            // Protected Forensic Work Mode was removed: ignore the flag from agents that predate its removal.
            false,
            null);

        if (updated is null)
        {
            return ForbiddenProblem("Device is not active.");
        }

        var confirmedWakes = await powerRepository.ConfirmAwaitingWakeForDeviceAsync(
            deviceId,
            nowUtc,
            cancellationToken);

        if (confirmedWakes.Count > 0)
        {
            var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);
            foreach (var confirmedWake in confirmedWakes)
            {
                await auditRepository.AppendAsync(
                    AuditEvent.Create(
                        "Device",
                        deviceId.ToString("D"),
                        "WakeConfirmedByHeartbeat",
                        "WakeRequest",
                        confirmedWake.WakeRequestId.ToString("D"),
                        "Confirmed",
                        updated.SiteId,
                        correlationId,
                        nowUtc,
                        JsonSerializer.Serialize(new
                        {
                            targetDeviceId = confirmedWake.TargetDeviceId,
                            bootId = request.BootId,
                            confirmedAtUtc = confirmedWake.ConfirmedAtUtc
                        })),
                    cancellationToken);
            }
        }

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                "DeviceHeartbeat",
                updated.DeviceId,
                updated.RowVersion,
                updated.SiteId,
                updated.AssignedUserSid,
                nowUtc),
            cancellationToken);

        return Results.Ok(new HeartbeatResponse(
            updated.PolicyRevision,
            nowUtc,
            ProtocolConstants.DefaultHeartbeatSeconds));
    }

    private static async Task<IResult> IngestMetricsBatch(
        MetricsBatchRequest request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ITelemetryRepository telemetryRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!actor.IsDevice || actor.DeviceId is not Guid deviceId || !ScopeAuthorizationService.CanSendHeartbeat(actor, deviceId))
        {
            return ForbiddenProblem("Valid device certificate authentication is required.");
        }

        var existing = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (existing is null || existing.EnrollmentState != EnrollmentState.Active)
        {
            return ForbiddenProblem("Device is not active.");
        }

        if (request.Samples is null || request.Samples.Count == 0)
        {
            return ValidationProblem("At least one metric sample is required.");
        }

        if (request.Samples.Count > 200)
        {
            return ValidationProblem("A metrics batch cannot exceed 200 samples.");
        }

        if (request.Samples.Any(s => s is null))
        {
            return ValidationProblem("Samples must not contain null entries.");
        }

        if (request.Volumes is not null && request.Volumes.Any(v => v is null))
        {
            return ValidationProblem("Volumes must not contain null entries.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var sanitizedSamples = request.Samples
            .Select(s => TelemetrySanitizer.SanitizeSample(deviceId, s, nowUtc))
            .ToArray();

        var sanitizedVolumes = request.Volumes?
            .Select(v => TelemetrySanitizer.SanitizeVolume(deviceId, v))
            .ToArray();

        var sanitizedProcessSnapshot = request.ProcessSnapshot is null
            ? null
            : TelemetrySanitizer.SanitizeProcessSnapshot(deviceId, request.ProcessSnapshot);

        var result = await telemetryRepository.IngestBatchAsync(
            deviceId,
            sanitizedSamples,
            sanitizedVolumes,
            sanitizedProcessSnapshot,
            cancellationToken);

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                "DeviceTelemetryUpdated",
                existing.DeviceId,
                existing.RowVersion,
                existing.SiteId,
                existing.AssignedUserSid,
                nowUtc),
            cancellationToken);

        return Results.Ok(new MetricsBatchResponse(
            result.AcceptedSamples,
            result.DuplicateSamples,
            nowUtc));
    }

    private static async Task<IResult> GetMyWorkstations(
        HttpContext context,
        IDeviceRepository deviceRepository,
        ITelemetryRepository telemetryRepository,
        IUserAccountRepository userRepository,
        IDeviceIdentityRepository identityRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        var devices = new List<Device>();
        foreach (var key in actor.AssigneeKeys())
        {
            devices.AddRange(await deviceRepository.ListAsync(
                assignedUserSid: key,
                allSites: true,
                cancellationToken: cancellationToken));
        }

        devices = devices.DistinctBy(d => d.DeviceId).ToList();

        var summaries = await BuildDeviceSummariesAsync(
            devices,
            telemetryRepository,
            userRepository,
            identityRepository,
            timeProvider.GetUtcNow(),
            cancellationToken);
        return Results.Ok(summaries);
    }

    private static async Task<IResult> GetWorkstations(
        string? siteId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ITelemetryRepository telemetryRepository,
        IUserAccountRepository userRepository,
        IDeviceIdentityRepository identityRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewAllWorkstations(actor))
        {
            return ForbiddenProblem("Caller role is not authorized to list workstations.");
        }

        if (!string.IsNullOrWhiteSpace(siteId) && !actor.CanAccessSite(siteId.Trim()))
        {
            return ForbiddenProblem("Caller is not authorized for the requested site.");
        }

        var devices = await deviceRepository.ListAsync(
            siteId: string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim(),
            allowedSiteIds: actor.AllowedSiteIds,
            allSites: actor.AllSitesAccess,
            cancellationToken: cancellationToken);

        var summaries = await BuildDeviceSummariesAsync(
            devices,
            telemetryRepository,
            userRepository,
            identityRepository,
            timeProvider.GetUtcNow(),
            cancellationToken);
        return Results.Ok(summaries);
    }

    private static async Task<IResult> GetWorkstationById(
        Guid id,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IUserAccountRepository userRepository,
        IDeviceIdentityRepository identityRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var device = await deviceRepository.GetByIdAsync(id, cancellationToken);
        if (device is null)
        {
            return Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{id}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewWorkstation(actor, device.SiteId, device.AssignedUserSid))
        {
            return ForbiddenProblem("Caller is not authorized to view this workstation.");
        }

        var sessions = await deviceRepository.GetSessionsAsync(id, cancellationToken);
        var history = await deviceRepository.GetAssignmentHistoryAsync(id, cancellationToken);
        var userMap = await BuildUserDisplayNameMapAsync(userRepository, identityRepository, cancellationToken);
        var assignedDisplay = ResolveUserDisplayName(device.AssignedUserSid, userMap);
        var nowUtc = timeProvider.GetUtcNow();
        var profile = await identityRepository.GetProfileAsync(id, cancellationToken) ?? DeviceProfile.Default(id);
        var directory = await identityRepository.ListDirectoryUsersAsync(cancellationToken);
        var counts = await identityRepository.CountSignInsAsync(id, nowUtc - DeviceIdentityEndpoints.AssignmentWindow, cancellationToken);
        var frequentUsers = counts
            .Take(10)
            .Select(c =>
            {
                directory.TryGetValue(c.UserSid, out var entry);
                return new DeviceSignInSummaryDto(
                    c.UserSid,
                    DeviceIdentityEndpoints.ShortAccountName(entry?.AccountName),
                    entry?.DisplayName,
                    c.SignIns,
                    c.LastLogonAtUtc);
            })
            .ToArray();
        return Results.Ok(ToDetailDto(device, sessions, history, nowUtc, assignedDisplay) with
        {
            Alias = profile.Alias,
            AssignmentMode = profile.AssignmentMode,
            FrequentUsers = frequentUsers
        });
    }

    private static async Task<IResult> GetWorkstationTelemetry(
        Guid id,
        int? sampleLimit,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ITelemetryRepository telemetryRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var device = await deviceRepository.GetByIdAsync(id, cancellationToken);
        if (device is null)
        {
            return Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{id}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewWorkstation(actor, device.SiteId, device.AssignedUserSid))
        {
            return ForbiddenProblem("Caller is not authorized to view this workstation.");
        }

        var safeLimit = Math.Clamp(sampleLimit ?? 60, 1, 500);
        var snapshot = await telemetryRepository.GetLatestTelemetryAsync(id, safeLimit, cancellationToken);
        var nowUtc = timeProvider.GetUtcNow();

        var recentSamples = snapshot.Samples
            .Select(ToMetricSampleDto)
            .ToArray();

        var volumes = snapshot.Volumes
            .Select(v => new VolumeSnapshotDto(
                v.VolumeId,
                v.DriveType,
                v.TotalBytes,
                v.FreeBytes,
                v.ObservedAtUtc))
            .ToArray();

        ProcessSnapshotDto? latestProcessSnapshot = snapshot.LatestProcessSnapshot is null
            ? null
            : new ProcessSnapshotDto(
                snapshot.LatestProcessSnapshot.SnapshotId,
                snapshot.LatestProcessSnapshot.SampledAtUtc,
                snapshot.LatestProcessSnapshot.Processes
                    .Select(p => new ProcessEntryDto(
                        p.ImageName,
                        p.Pid,
                        p.StartTimeUtc,
                        p.CpuPercent,
                        p.WorkingSetBytes))
                    .ToArray());

        var response = new DeviceTelemetryResponse(
            device.DeviceId,
            DeviceConnectivityEvaluator.Evaluate(device.LastSeenUtc, nowUtc).ToString(),
            device.LastSeenUtc,
            recentSamples.FirstOrDefault(),
            recentSamples,
            volumes,
            latestProcessSnapshot);

        return Results.Ok(response);
    }

    private static async Task<IResult> UpdateWorkstationAssignment(
        Guid id,
        UpdateAssignmentRequest request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IDeviceIdentityRepository identityRepository,
        IAuditRepository auditRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await deviceRepository.GetByIdAsync(id, cancellationToken);
        if (existing is null)
        {
            return Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{id}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageAssignment(actor, existing.SiteId))
        {
            return ForbiddenProblem("Caller is not authorized to manage assignments for this site.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await deviceRepository.UpdateAssignmentAsync(
            id,
            request.AssetNumber,
            request.AssignedUserSid,
            actor.UserSid,
            request.ExpectedRowVersion,
            nowUtc,
            cancellationToken);

        if (result.Status == AssignmentUpdateStatus.NotFound || result.Device is null)
        {
            return Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{id}' was not found.");
        }

        if (result.Status == AssignmentUpdateStatus.ConcurrencyConflict)
        {
            return Problem(
                StatusCodes.Status409Conflict,
                "RowVersion conflict",
                "The workstation was modified by another request. Reload and retry with the current RowVersion.");
        }

        if (result.Status == AssignmentUpdateStatus.DuplicateAssetNumber)
        {
            return Problem(
                StatusCodes.Status409Conflict,
                "Duplicate asset number",
                "The specified asset number is already assigned to another workstation.");
        }

        var updated = result.Device;
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);

        // An administrator choosing the user pins the assignment; automatic assignment stops changing it.
        if (!string.Equals(existing.AssignedUserSid, updated.AssignedUserSid, StringComparison.OrdinalIgnoreCase))
        {
            var profile = await identityRepository.GetProfileAsync(id, cancellationToken) ?? DeviceProfile.Default(id);
            await identityRepository.UpsertProfileAsync(
                profile with { AssignmentMode = DeviceAssignmentModes.Manual, UpdatedBySid = actor.UserSid, UpdatedAtUtc = nowUtc },
                cancellationToken);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "WorkstationAssignmentUpdated",
                "Device",
                updated.DeviceId.ToString("D"),
                "Success",
                updated.SiteId,
                correlationId,
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    assetNumber = updated.AssetNumber,
                    assignedUserSid = updated.AssignedUserSid,
                    rowVersion = updated.RowVersion
                })),
            cancellationToken);

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                "WorkstationAssignmentUpdated",
                updated.DeviceId,
                updated.RowVersion,
                updated.SiteId,
                updated.AssignedUserSid,
                nowUtc),
            cancellationToken);

        var sessions = await deviceRepository.GetSessionsAsync(id, cancellationToken);
        var history = await deviceRepository.GetAssignmentHistoryAsync(id, cancellationToken);
        return Results.Ok(ToDetailDto(updated, sessions, history, nowUtc));
    }

    private static async Task<IResult> RevokeWorkstation(
        Guid id,
        RevokeDeviceRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IAuditRepository auditRepository,
        IOutboxRepository outboxRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await deviceRepository.GetByIdAsync(id, cancellationToken);
        if (existing is null)
        {
            return Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{id}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanRevokeDevice(actor, existing.SiteId))
        {
            return ForbiddenProblem("Caller is not authorized to revoke devices in this site.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var reason = string.IsNullOrWhiteSpace(request?.Reason) ? "Revoked by administrator" : request.Reason.Trim();
        var result = await deviceRepository.RevokeAsync(id, actor.UserSid, reason, nowUtc, cancellationToken);

        if (result.Status == RevokeDeviceStatus.NotFound || result.Device is null)
        {
            return Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{id}' was not found.");
        }

        if (result.Status == RevokeDeviceStatus.AlreadyRevoked)
        {
            return Problem(StatusCodes.Status409Conflict, "Device already revoked", "This workstation has already been revoked.");
        }

        var updated = result.Device;
        var correlationId = CorrelationIdMiddleware.GetCorrelationId(context);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "DeviceRevoked",
                "Device",
                updated.DeviceId.ToString("D"),
                "Success",
                updated.SiteId,
                correlationId,
                nowUtc,
                JsonSerializer.Serialize(new { reason })),
            cancellationToken);

        await outboxRepository.EnqueueAsync(
            new OutboxEventRecord(
                Guid.NewGuid(),
                "DeviceRevoked",
                updated.DeviceId,
                updated.RowVersion,
                updated.SiteId,
                updated.AssignedUserSid,
                nowUtc),
            cancellationToken);

        return Results.Ok(ToSummaryDto(updated, nowUtc));
    }

    private static async Task<IResult> GetAuditEvents(
        int? page,
        int? pageSize,
        string? siteId,
        string? action,
        string? actorId,
        string? result,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        HttpContext context,
        IAuditRepository auditRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewAudit(actor))
        {
            return ForbiddenProblem("Caller is not authorized to view audit events.");
        }

        if (!string.IsNullOrWhiteSpace(siteId) && !actor.CanAccessSite(siteId.Trim()))
        {
            return ForbiddenProblem("Caller is not authorized to query audit events for the requested site.");
        }

        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value > toUtc.Value)
        {
            return ValidationProblem("fromUtc must be earlier than or equal to toUtc.");
        }

        var safePage = Math.Max(1, page ?? 1);
        var safePageSize = Math.Clamp(pageSize ?? 50, 1, 200);

        var (items, totalCount) = await auditRepository.QueryAsync(
            safePage,
            safePageSize,
            string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim(),
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            action,
            actorId,
            result,
            fromUtc,
            toUtc,
            cancellationToken);

        var dtos = items
            .Select(e => new AuditEventDto(
                e.EventId,
                e.ActorType,
                e.ActorId,
                e.Action,
                e.ObjectType,
                e.ObjectId,
                e.Result,
                e.SiteId,
                e.CorrelationId,
                e.OccurredAtUtc,
                e.SummaryJson))
            .ToArray();

        return Results.Ok(new PagedResponse<AuditEventDto>(dtos, safePage, safePageSize, totalCount));
    }

    private static MetricSampleDto ToMetricSampleDto(DeviceMetricSample sample) =>
        new(
            sample.BootId,
            sample.SampleSequence,
            sample.SampledAtUtc,
            sample.CpuPercent,
            sample.MemoryUsedPercent,
            sample.MemoryUsedBytes,
            sample.MemoryTotalBytes,
            sample.GpuPercent,
            sample.DiskActivePercent);

    private static async Task<DeviceSummaryDto[]> BuildDeviceSummariesAsync(
        IReadOnlyList<Device> devices,
        ITelemetryRepository telemetryRepository,
        IUserAccountRepository userRepository,
        IDeviceIdentityRepository identityRepository,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (devices.Count == 0)
        {
            return Array.Empty<DeviceSummaryDto>();
        }

        var userDisplayMap = await BuildUserDisplayNameMapAsync(userRepository, identityRepository, cancellationToken);
        var profiles = await identityRepository.ListProfilesAsync(cancellationToken);

        var summaries = new DeviceSummaryDto[devices.Count];
        for (var i = 0; i < devices.Count; i++)
        {
            var device = devices[i];
            var connectivity = DeviceConnectivityEvaluator.Evaluate(device.LastSeenUtc, nowUtc);
            var snapshot = await telemetryRepository.GetLatestTelemetryAsync(device.DeviceId, sampleLimit: 1, cancellationToken);
            var latestSample = snapshot.Samples.FirstOrDefault();

            // Offline workstations never show stale metrics as live or zero-filled.
            var isOffline = connectivity == ConnectivityState.Offline;
            double? cpuPercent = isOffline ? null : latestSample?.CpuPercent;
            double? ramPercent = isOffline ? null : latestSample?.MemoryUsedPercent;
            long? ramUsed = isOffline ? null : latestSample?.MemoryUsedBytes;
            long? ramTotal = isOffline ? null : latestSample?.MemoryTotalBytes;
            double? gpuPercent = isOffline ? null : latestSample?.GpuPercent;

            DeviceVolume? fullestVolume = null;
            double? fullestPercent = null;
            if (!isOffline)
            {
                foreach (var vol in snapshot.Volumes)
                {
                    if (vol.TotalBytes <= 0)
                    {
                        continue;
                    }

                    var usedBytes = Math.Max(0, vol.TotalBytes - Math.Clamp(vol.FreeBytes, 0, vol.TotalBytes));
                    var pct = Math.Round(usedBytes * 100.0 / vol.TotalBytes, 1);
                    if (fullestPercent is null || pct > fullestPercent.Value)
                    {
                        fullestPercent = pct;
                        fullestVolume = vol;
                    }
                }
            }

            var isProtected = device.ProtectedModeActive;
            var protectedReason = device.ProtectedModeReason;
            var assignedDisplay = ResolveUserDisplayName(device.AssignedUserSid, userDisplayMap);
            var profile = profiles.TryGetValue(device.DeviceId, out var p) ? p : DeviceProfile.Default(device.DeviceId);

            summaries[i] = new DeviceSummaryDto(
                device.DeviceId,
                device.SiteId,
                device.Hostname,
                device.AssetNumber,
                device.AssignedUserSid,
                device.EnrollmentState.ToString(),
                connectivity.ToString(),
                device.LastSeenUtc,
                device.PolicyRevision,
                device.RowVersion,
                device.AgentVersion,
                assignedDisplay,
                isProtected,
                protectedReason,
                cpuPercent,
                ramPercent,
                ramUsed,
                ramTotal,
                gpuPercent,
                fullestPercent,
                fullestVolume?.VolumeId,
                fullestVolume?.FreeBytes,
                fullestVolume?.TotalBytes,
                latestSample?.SampledAtUtc,
                fullestVolume?.ObservedAtUtc,
                profile.Alias,
                profile.AssignmentMode);
        }

        return summaries;
    }

    private static async Task<Dictionary<string, string>> BuildUserDisplayNameMapAsync(
        IUserAccountRepository userRepository,
        IDeviceIdentityRepository identityRepository,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Every Windows user an agent has seen ("Luke Mulvaney (48348)"), including users without a Hive role.
        foreach (var entry in (await identityRepository.ListDirectoryUsersAsync(cancellationToken)).Values)
        {
            var label = DirectoryLabel(entry);
            if (label is not null)
            {
                map[entry.UserSid] = label;
            }
        }

        var users = await userRepository.ListAsync(cancellationToken);
        foreach (var user in users)
        {
            if (!string.IsNullOrWhiteSpace(user.DisplayName))
            {
                // Directory labels (with the account name) win for Windows accounts.
                map.TryAdd(user.SubjectId, user.DisplayName);
                map[user.Username] = user.DisplayName;
                map[user.UserId.ToString("D")] = user.DisplayName;
            }
        }

        return map;
    }

    internal static string? DirectoryLabel(DirectoryUser entry)
    {
        var account = DeviceIdentityEndpoints.ShortAccountName(entry.AccountName);
        var display = entry.DisplayName;
        if (!string.IsNullOrWhiteSpace(display) && !string.IsNullOrWhiteSpace(account) &&
            !string.Equals(display, account, StringComparison.OrdinalIgnoreCase))
        {
            return $"{display} ({account})";
        }

        return string.IsNullOrWhiteSpace(display) ? account : display;
    }

    private static string? ResolveUserDisplayName(
        string? assignedUserSid,
        IReadOnlyDictionary<string, string> userDisplayMap)
    {
        if (string.IsNullOrWhiteSpace(assignedUserSid))
        {
            return null;
        }

        var trimmed = assignedUserSid.Trim();
        return userDisplayMap.TryGetValue(trimmed, out var display)
            ? display
            : trimmed;
    }

    private static DeviceSummaryDto ToSummaryDto(Device device, DateTimeOffset nowUtc) =>
        new(
            device.DeviceId,
            device.SiteId,
            device.Hostname,
            device.AssetNumber,
            device.AssignedUserSid,
            device.EnrollmentState.ToString(),
            DeviceConnectivityEvaluator.Evaluate(device.LastSeenUtc, nowUtc).ToString(),
            device.LastSeenUtc,
            device.PolicyRevision,
            device.RowVersion,
            device.AgentVersion);

    private static DeviceDetailDto ToDetailDto(
        Device device,
        IReadOnlyList<DeviceSession> sessions,
        IReadOnlyList<DeviceAssignment> history,
        DateTimeOffset nowUtc,
        string? assignedUserDisplayName = null) =>
        new(
            device.DeviceId,
            device.SiteId,
            device.Hostname,
            device.AssetNumber,
            device.AssignedUserSid,
            device.EnrollmentState.ToString(),
            DeviceConnectivityEvaluator.Evaluate(device.LastSeenUtc, nowUtc).ToString(),
            device.LastSeenUtc,
            device.EnrolledAtUtc,
            device.BootId,
            device.AgentVersion,
            device.PolicyRevision,
            device.RowVersion,
            sessions.Select(s => new ObservedSessionDto(s.SessionId, s.UserSid, s.SessionState, s.ObservedAtUtc)).ToArray(),
            history.Select(h => new DeviceAssignmentHistoryDto(h.AssignmentId, h.DeviceId, h.UserSid, h.AssignedBySid, h.ValidFromUtc, h.ValidToUtc)).ToArray(),
            assignedUserDisplayName);

    internal static IResult ValidationProblem(string detail) =>
        Results.Problem(
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            title: "Validation failed");

    internal static IResult ForbiddenProblem(string detail) =>
        Results.Problem(
            detail: detail,
            statusCode: StatusCodes.Status403Forbidden,
            title: "Forbidden");

    internal static IResult Problem(int statusCode, string title, string? detail) =>
        Results.Problem(
            detail: detail,
            statusCode: statusCode,
            title: title);
}
