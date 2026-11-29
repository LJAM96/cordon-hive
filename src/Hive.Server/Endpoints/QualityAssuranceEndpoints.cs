using System.Text;
using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Devices;
using Hive.Domain.Enrollment;
using Hive.Domain.Identity;
using Hive.Domain.Software;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;

namespace Hive.Server.Endpoints;

public static class QualityAssuranceEndpoints
{
    private const int MaxStringLength = 512;

    public static RouteGroupBuilder MapQualityAssuranceEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/quality/config-profiles", ListConfigProfiles)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/quality/config-profiles", CreateConfigProfile)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/quality/validations", ListValidationRecords)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/quality/validations", CreateValidationRecord)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/quality/validations/{recordId:guid}/review", ReviewValidationRecord)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/quality/validations/{recordId:guid}/withdraw", WithdrawValidationRecord)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/quality/exceptions", ListValidationExceptions)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/quality/exceptions", CreateValidationException)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/agent/quality/observations", RecordModuleObservation)
            .RequireAuthorization(HiveAuthPolicies.DeviceOnly);

        api.MapGet("/quality/reports/as-of", GetAsOfReport)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/quality/reports/as-of/export", ExportAsOfReport)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> ListConfigProfiles(
        Guid? productId,
        HttpContext context,
        IQualityAssuranceRepository qaRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewQualityRegister(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view approved configuration profiles.");
        }

        var profiles = await qaRepository.ListConfigProfilesAsync(productId, cancellationToken);
        return Results.Ok(profiles.Select(ToProfileDto).ToArray());
    }

    private static async Task<IResult> CreateConfigProfile(
        CreateApprovedConfigProfileRequest? request,
        HttpContext context,
        ISoftwareRepository softwareRepository,
        IQualityAssuranceRepository qaRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanSubmitValidationRecord(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to register approved configuration profiles.");
        }

        if (request is null || request.ProductId == Guid.Empty || string.IsNullOrWhiteSpace(request.Name))
        {
            return HiveApiEndpoints.ValidationProblem("ProductId, Name, and AllowlistedSettings are required.");
        }

        var product = await softwareRepository.GetProductByIdAsync(request.ProductId, cancellationToken);
        if (product is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Product not found", $"Software product '{request.ProductId}' was not found.");
        }

        var (isValid, sha, reasonCode, msg) = ApprovedConfigProfileValidator.ValidateAndComputeDigest(request.AllowlistedSettings);
        if (!isValid)
        {
            return HiveApiEndpoints.ValidationProblem($"{reasonCode}: {msg}");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var profile = await qaRepository.CreateConfigProfileAsync(
            new ApprovedConfigProfile(
                Guid.NewGuid(),
                request.ProductId,
                BoundString(request.Name, 160),
                new Dictionary<string, string>(request.AllowlistedSettings, StringComparer.Ordinal),
                sha,
                actor.UserSid,
                nowUtc),
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "QaConfigProfileCreated",
            "ApprovedConfigProfile",
            profile.ProfileId.ToString("D"),
            "Success",
            null,
            nowUtc,
            new { profile.ProductId, profile.CanonicalSha256 },
            cancellationToken);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/quality/config-profiles/{profile.ProfileId:D}", ToProfileDto(profile));
    }

    private static async Task<IResult> ListValidationRecords(
        Guid? productId,
        Guid? releaseId,
        HttpContext context,
        IQualityAssuranceRepository qaRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewQualityRegister(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view the Quality Assurance register.");
        }

        var records = await qaRepository.ListValidationRecordsAsync(productId, releaseId, cancellationToken);
        return Results.Ok(records.Select(ToRecordDto).ToArray());
    }

    private static async Task<IResult> CreateValidationRecord(
        CreateValidationRecordRequest? request,
        HttpContext context,
        ISoftwareRepository softwareRepository,
        IQualityAssuranceRepository qaRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanSubmitValidationRecord(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to submit validation records.");
        }

        if (request is null ||
            request.ProductId == Guid.Empty ||
            request.ReleaseId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.IntendedUse) ||
            string.IsNullOrWhiteSpace(request.ValidationScope) ||
            string.IsNullOrWhiteSpace(request.MethodLimitations) ||
            request.Modules is null ||
            request.Modules.Count == 0)
        {
            return HiveApiEndpoints.ValidationProblem("ProductId, ReleaseId, Modules, IntendedUse, ValidationScope, and MethodLimitations are required.");
        }

        if (request.ReviewDueUtc <= request.EffectiveFromUtc)
        {
            return HiveApiEndpoints.ValidationProblem("ReviewDueUtc must be strictly after EffectiveFromUtc.");
        }

        var release = await softwareRepository.GetReleaseByIdAsync(request.ReleaseId, cancellationToken);
        if (release is null || release.ProductId != request.ProductId)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Release not found", "Specified software release does not exist for this product.");
        }

        var (refValid, normalizedRef, refCode, refMsg) = ValidationReportReferenceValidator.Validate(request.ReportReference);
        if (!refValid)
        {
            return HiveApiEndpoints.ValidationProblem($"{refCode}: {refMsg}");
        }

        if (request.ConfigProfileId.HasValue)
        {
            var profile = await qaRepository.GetConfigProfileByIdAsync(request.ConfigProfileId.Value, cancellationToken);
            if (profile is null || profile.ProductId != request.ProductId)
            {
                return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Config profile not found", "Referenced approved configuration profile was not found for this product.");
            }
        }

        var sanitizedModules = request.Modules
            .Where(m => m is not null && !string.IsNullOrWhiteSpace(m.ModuleName) && !string.IsNullOrWhiteSpace(m.ExpectedVersion))
            .Select(m => new ValidationModuleSpecDto(
                BoundString(m.ModuleName, 128),
                BoundString(m.ExpectedVersion, 64),
                string.IsNullOrWhiteSpace(m.ExpectedSha256) ? null : m.ExpectedSha256.Trim().ToLowerInvariant()))
            .ToArray();

        if (sanitizedModules.Length == 0)
        {
            return HiveApiEndpoints.ValidationProblem("At least one valid module specification is required.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var record = await qaRepository.CreateValidationRecordAsync(
            new ValidationRecord(
                Guid.NewGuid(),
                request.ProductId,
                request.ReleaseId,
                RevisionNumber: 1,
                request.SupersedesRecordId,
                sanitizedModules,
                BoundString(request.IntendedUse, MaxStringLength),
                BoundString(request.ValidationScope, MaxStringLength),
                request.TestedOsBuild,
                request.ConfigProfileId,
                normalizedRef,
                string.IsNullOrWhiteSpace(request.ReportSha256) ? null : request.ReportSha256.Trim().ToLowerInvariant(),
                BoundString(request.MethodLimitations, MaxStringLength),
                ValidationRecordStatus.UnderReview,
                actor.UserSid,
                ApprovedBySid: null,
                request.EffectiveFromUtc,
                request.ReviewDueUtc,
                nowUtc,
                ApprovedAtUtc: null,
                RevokedAtUtc: null,
                RevokedReason: null),
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "QaValidationRecordSubmitted",
            "ValidationRecord",
            record.ValidationRecordId.ToString("D"),
            "Success",
            null,
            nowUtc,
            new { record.ProductId, record.ReleaseId, record.RevisionNumber },
            cancellationToken);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/quality/validations/{record.ValidationRecordId:D}", ToRecordDto(record));
    }

    private static async Task<IResult> ReviewValidationRecord(
        Guid recordId,
        ReviewValidationRecordRequest? request,
        HttpContext context,
        IQualityAssuranceRepository qaRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return HiveApiEndpoints.ValidationProblem("Review payload is required.");
        }

        var existing = await qaRepository.GetValidationRecordByIdAsync(recordId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Validation record not found", $"Validation record '{recordId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanApproveValidationRecord(actor, existing.SubmittedBySid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Independent quality approver is required (submitter cannot approve their own validation record).");
        }

        if (existing.Status is ValidationRecordStatus.Withdrawn or ValidationRecordStatus.Superseded)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Validation record immutable", $"Validation record is '{existing.Status}' and cannot be reviewed.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var updated = await qaRepository.ReviewValidationRecordAsync(
            recordId,
            request.Approve,
            actor.UserSid,
            string.IsNullOrWhiteSpace(request.Reason) ? null : BoundString(request.Reason, MaxStringLength),
            nowUtc,
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            request.Approve ? "QaValidationRecordApproved" : "QaValidationRecordRejected",
            "ValidationRecord",
            recordId.ToString("D"),
            updated!.Status.ToString(),
            null,
            nowUtc,
            new { updated.ProductId, updated.ReleaseId, updated.RevisionNumber },
            cancellationToken);

        return Results.Ok(ToRecordDto(updated));
    }

    private static async Task<IResult> WithdrawValidationRecord(
        Guid recordId,
        WithdrawValidationRecordRequest? request,
        HttpContext context,
        IQualityAssuranceRepository qaRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Withdrawal Reason is required.");
        }

        var existing = await qaRepository.GetValidationRecordByIdAsync(recordId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Validation record not found", $"Validation record '{recordId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!actor.HasAnyRole(HiveRole.SoftwareApprover, HiveRole.Administrator))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to withdraw validation records.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var updated = await qaRepository.WithdrawValidationRecordAsync(
            recordId,
            BoundString(request.Reason, MaxStringLength),
            nowUtc,
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "QaValidationRecordWithdrawn",
            "ValidationRecord",
            recordId.ToString("D"),
            "Withdrawn",
            null,
            nowUtc,
            new { updated!.ProductId, updated.ReleaseId, Reason = updated.RevokedReason },
            cancellationToken);

        return Results.Ok(ToRecordDto(updated));
    }

    private static async Task<IResult> ListValidationExceptions(
        Guid? productId,
        HttpContext context,
        IQualityAssuranceRepository qaRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewQualityRegister(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view validation exceptions.");
        }

        var list = await qaRepository.ListValidationExceptionsAsync(productId, cancellationToken);
        var scoped = list
            .Where(e => string.Equals(e.SiteId, "*", StringComparison.Ordinal) || actor.CanAccessSite(e.SiteId))
            .Select(ToExceptionDto)
            .ToArray();
        return Results.Ok(scoped);
    }

    private static async Task<IResult> CreateValidationException(
        CreateValidationExceptionRequest? request,
        HttpContext context,
        IQualityAssuranceRepository qaRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null ||
            string.IsNullOrWhiteSpace(request.SiteId) ||
            request.ProductId == Guid.Empty ||
            request.ReleaseId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.Reason) ||
            string.IsNullOrWhiteSpace(request.RequestedBySid))
        {
            return HiveApiEndpoints.ValidationProblem("SiteId, ProductId, ReleaseId, Reason, and RequestedBySid are required.");
        }

        if (request.ExpiresAtUtc <= request.StartsAtUtc)
        {
            return HiveApiEndpoints.ValidationProblem("ExpiresAtUtc must be strictly after StartsAtUtc.");
        }

        var siteId = request.SiteId.Trim();
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageValidationExceptions(actor, siteId, request.RequestedBySid.Trim()))
        {
            return HiveApiEndpoints.ForbiddenProblem("Independent quality approver/administrator is required for validation exceptions.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var exception = await qaRepository.CreateValidationExceptionAsync(
            new ValidationException(
                Guid.NewGuid(),
                siteId,
                request.DeviceId,
                request.ProductId,
                request.ReleaseId,
                BoundString(request.Reason, MaxStringLength),
                request.RequestedBySid.Trim(),
                actor.UserSid,
                request.StartsAtUtc,
                request.ExpiresAtUtc,
                RevokedAtUtc: null,
                RevokedReason: null),
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "QaValidationExceptionCreated",
            "ValidationException",
            exception.ExceptionId.ToString("D"),
            "Success",
            exception.SiteId,
            nowUtc,
            new { exception.ProductId, exception.ReleaseId, exception.DeviceId, exception.ExpiresAtUtc },
            cancellationToken);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/quality/exceptions/{exception.ExceptionId:D}", ToExceptionDto(exception));
    }

    private static async Task<IResult> RecordModuleObservation(
        ModuleIntegrityObservationRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IQualityAssuranceRepository qaRepository,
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

        if (request is null || request.ProductId == Guid.Empty || request.Modules is null)
        {
            return HiveApiEndpoints.ValidationProblem("ProductId and Modules list are required.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var sanitizedModules = request.Modules
            .Where(m => m is not null && !string.IsNullOrWhiteSpace(m.ModuleName))
            .Take(100)
            .Select(m => new ObservedModuleDto(
                BoundString(m.ModuleName, 128),
                string.IsNullOrWhiteSpace(m.ObservedVersion) ? null : BoundString(m.ObservedVersion, 64),
                string.IsNullOrWhiteSpace(m.ObservedSha256) ? null : m.ObservedSha256.Trim().ToLowerInvariant(),
                string.IsNullOrWhiteSpace(m.SignerSubject) ? null : BoundString(m.SignerSubject, 256),
                string.IsNullOrWhiteSpace(m.Source) ? "Unknown" : BoundString(m.Source, 64),
                m.ObservedAtUtc))
            .ToArray();

        var stored = await qaRepository.AppendObservationAsync(
            new ModuleIntegrityObservationRecord(
                Guid.NewGuid(),
                deviceId,
                request.ProductId,
                request.ReleaseId,
                sanitizedModules,
                string.IsNullOrWhiteSpace(request.ObservedConfigSha256) ? null : request.ObservedConfigSha256.Trim().ToLowerInvariant(),
                request.ObservedOsBuild,
                request.ObservedAtUtc,
                nowUtc),
            cancellationToken);

        return Results.Ok(new ModuleIntegrityObservationDto(
            stored.ObservationId,
            stored.DeviceId,
            stored.ProductId,
            stored.ReleaseId,
            stored.Modules,
            stored.ObservedConfigSha256,
            stored.ObservedOsBuild,
            stored.ObservedAtUtc,
            stored.RecordedAtUtc));
    }

    private static async Task<IResult> GetAsOfReport(
        DateTimeOffset? asOfUtc,
        string? siteId,
        Guid? productId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        IQualityAssuranceRepository qaRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewQualityRegister(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to query Quality Assurance compliance reports.");
        }

        if (!string.IsNullOrWhiteSpace(siteId) && !actor.CanAccessSite(siteId.Trim()))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller does not have access to the requested site.");
        }

        var report = await BuildAsOfReportAsync(
            actor,
            asOfUtc ?? timeProvider.GetUtcNow(),
            siteId,
            productId,
            deviceRepository,
            softwareRepository,
            qaRepository,
            timeProvider,
            cancellationToken);

        return Results.Ok(report);
    }

    private static async Task<IResult> ExportAsOfReport(
        string? format,
        DateTimeOffset? asOfUtc,
        string? siteId,
        Guid? productId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        IQualityAssuranceRepository qaRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanExportQualityReport(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to export Quality Assurance compliance reports.");
        }

        if (!string.IsNullOrWhiteSpace(siteId) && !actor.CanAccessSite(siteId.Trim()))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller does not have access to the requested site.");
        }

        var normalizedFormat = string.IsNullOrWhiteSpace(format) ? "csv" : format.Trim().ToLowerInvariant();
        if (normalizedFormat is not ("csv" or "jsonl"))
        {
            return HiveApiEndpoints.ValidationProblem("Export format must be 'csv' or 'jsonl'.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var effectiveAsOf = asOfUtc ?? nowUtc;
        var report = await BuildAsOfReportAsync(
            actor,
            effectiveAsOf,
            siteId,
            productId,
            deviceRepository,
            softwareRepository,
            qaRepository,
            timeProvider,
            cancellationToken);

        var body = normalizedFormat == "jsonl"
            ? QualityReportExporter.ExportJsonLines(report)
            : QualityReportExporter.ExportCsv(report);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "QaAsOfReportExported",
            "AsOfComplianceReport",
            effectiveAsOf.ToString("O"),
            "Success",
            siteId?.Trim(),
            nowUtc,
            new { format = normalizedFormat, count = report.Items.Count, asOfUtc = effectiveAsOf },
            cancellationToken);

        context.Response.Headers.CacheControl = "no-store, no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Content-Disposition"] =
            $"attachment; filename=\"hive-qa-asof-{effectiveAsOf:yyyyMMddHHmmss}.{normalizedFormat}\"";

        var contentType = normalizedFormat == "jsonl"
            ? "application/x-ndjson; charset=utf-8"
            : "text/csv; charset=utf-8";

        return Results.Text(body, contentType, Encoding.UTF8);
    }

    private static async Task<AsOfComplianceReportDto> BuildAsOfReportAsync(
        ActorIdentity actor,
        DateTimeOffset asOfUtc,
        string? siteId,
        Guid? productId,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        IQualityAssuranceRepository qaRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var devices = await deviceRepository.ListAsync(
            siteId: siteId,
            allowedSiteIds: actor.AllowedSiteIds,
            allSites: actor.AllSitesAccess,
            assignedUserSid: null,
            cancellationToken: cancellationToken);

        var products = (await softwareRepository.ListProductsAsync(cancellationToken))
            .Where(p => !productId.HasValue || p.ProductId == productId.Value)
            .ToArray();

        var allRecords = await qaRepository.ListValidationRecordsAsync(productId, cancellationToken: cancellationToken);
        var profiles = (await qaRepository.ListConfigProfilesAsync(productId, cancellationToken))
            .ToDictionary(p => p.ProfileId);
        var exceptions = await qaRepository.ListValidationExceptionsAsync(productId, cancellationToken);

        var items = new List<AsOfDeviceComplianceItemDto>();
        foreach (var device in devices.OrderBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var product in products)
            {
                var productRecords = allRecords
                    .Where(r => r.ProductId == product.ProductId && r.CreatedAtUtc <= asOfUtc)
                    .ToArray();

                if (productRecords.Length == 0)
                {
                    continue;
                }

                var observation = await qaRepository.GetLatestObservationAsOfAsync(
                    device.DeviceId,
                    product.ProductId,
                    asOfUtc,
                    cancellationToken);

                var effectiveRecord = ResolveEffectiveRecordAsOf(productRecords, observation?.ReleaseId, asOfUtc);
                if (effectiveRecord is null)
                {
                    continue;
                }

                ApprovedConfigProfile? expectedProfile = null;
                if (effectiveRecord.ConfigProfileId is Guid profileId)
                {
                    profiles.TryGetValue(profileId, out expectedProfile);
                }

                var eval = ValidationComplianceEvaluator.Evaluate(
                    device.DeviceId,
                    device.SiteId,
                    effectiveRecord,
                    expectedProfile,
                    observation,
                    exceptions,
                    asOfUtc);

                items.Add(new AsOfDeviceComplianceItemDto(
                    device.DeviceId,
                    device.Hostname,
                    device.SiteId,
                    product.ProductId,
                    product.Name,
                    effectiveRecord.ValidationRecordId,
                    eval.Status.ToString(),
                    eval.ReasonCode,
                    eval.Reason,
                    observation?.ObservedAtUtc,
                    eval.ObservationGapHours,
                    eval.CoverageCaveat,
                    eval.ActiveExceptionId));
            }
        }

        var scopeSummary = !string.IsNullOrWhiteSpace(siteId)
            ? $"Site:{siteId.Trim()}"
            : actor.AllSitesAccess
                ? "AllSites"
                : $"Sites:{string.Join(",", actor.AllowedSiteIds.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))}";

        return new AsOfComplianceReportDto(
            asOfUtc,
            timeProvider.GetUtcNow(),
            scopeSummary,
            QualityReportExporter.StandardPolicyCaveat,
            items);
    }

    private static ValidationRecord? ResolveEffectiveRecordAsOf(
        IReadOnlyList<ValidationRecord> records,
        Guid? observedReleaseId,
        DateTimeOffset asOfUtc)
    {
        var matchingReleaseRecords = observedReleaseId.HasValue
            ? records.Where(r => r.ReleaseId == observedReleaseId.Value).ToArray()
            : records.ToArray();

        var candidates = matchingReleaseRecords.Length > 0 ? matchingReleaseRecords : records;

        // Determine if any superseding revision was already approved as of asOfUtc.
        var approvedByAsOfIds = candidates
            .Where(r => r.ApprovedAtUtc.HasValue && r.ApprovedAtUtc.Value <= asOfUtc && r.SupersedesRecordId.HasValue)
            .Select(r => r.SupersedesRecordId!.Value)
            .ToHashSet();

        return candidates
            .Where(r => !approvedByAsOfIds.Contains(r.ValidationRecordId))
            .OrderByDescending(r => r.RevisionNumber)
            .FirstOrDefault();
    }

    private static ApprovedConfigProfileDto ToProfileDto(ApprovedConfigProfile p) =>
        new(p.ProfileId, p.ProductId, p.Name, p.AllowlistedSettings, p.CanonicalSha256, p.CreatedBySid, p.CreatedAtUtc);

    private static ValidationRecordDto ToRecordDto(ValidationRecord r) =>
        new(
            r.ValidationRecordId,
            r.ProductId,
            r.ReleaseId,
            r.RevisionNumber,
            r.SupersedesRecordId,
            r.Modules,
            r.IntendedUse,
            r.ValidationScope,
            r.TestedOsBuild,
            r.ConfigProfileId,
            r.ReportReference,
            r.ReportSha256,
            r.MethodLimitations,
            r.Status.ToString(),
            r.SubmittedBySid,
            r.ApprovedBySid,
            r.EffectiveFromUtc,
            r.ReviewDueUtc,
            r.CreatedAtUtc,
            r.ApprovedAtUtc,
            r.RevokedAtUtc,
            r.RevokedReason);

    private static ValidationExceptionDto ToExceptionDto(ValidationException e) =>
        new(
            e.ExceptionId,
            e.SiteId,
            e.DeviceId,
            e.ProductId,
            e.ReleaseId,
            e.Reason,
            e.RequestedBySid,
            e.ApprovedBySid,
            e.StartsAtUtc,
            e.ExpiresAtUtc,
            e.RevokedAtUtc,
            e.RevokedReason);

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
