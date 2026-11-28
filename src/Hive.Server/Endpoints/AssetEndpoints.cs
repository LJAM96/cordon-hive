using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Assets;
using Hive.Domain.Audit;
using Hive.Domain.Identity;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;

namespace Hive.Server.Endpoints;

public static class AssetEndpoints
{
    private const int MaxReasonLength = 512;
    private const string RedactedSerial = "[REDACTED]";

    public static RouteGroupBuilder MapAssetEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/assets", CreateAsset)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/assets", ListAssets)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/assets/{id:guid}", GetAssetById)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/assets/{id:guid}/transition", TransitionAssetStatus)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/assets/{id:guid}/transfer", TransferAsset)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/assets/{id:guid}/verify", VerifyAsset)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/assets/{id:guid}/qr/revoke", RevokeAssetQr)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/assets/{id:guid}/qr-payload", GetAssetQrPayload)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/assets/reconcile/{deviceId:guid}", ReconcileDeviceAssets)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> CreateAsset(
        CreateAssetRequest? request,
        HttpContext context,
        IAssetRepository assetRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null ||
            string.IsNullOrWhiteSpace(request.AssetNumber) ||
            string.IsNullOrWhiteSpace(request.SiteId) ||
            string.IsNullOrWhiteSpace(request.Category))
        {
            return HiveApiEndpoints.ValidationProblem("AssetNumber, Category, and SiteId are required.");
        }

        var siteId = request.SiteId.Trim();
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageAssets(actor, siteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage assets in this site.");
        }

        if (AssetEvidenceExclusionValidator.IsExcludedAsExhibit(request.Category, request.Notes, out var exclusionCode))
        {
            return HiveApiEndpoints.ValidationProblem(
                $"Forensic exhibits and evidential media are excluded from the asset catalogue ({exclusionCode}).");
        }

        if (!TryParseEnum<AssetCategory>(request.Category, out _))
        {
            return HiveApiEndpoints.ValidationProblem($"Unsupported AssetCategory '{request.Category}'.");
        }

        if (!TryParseEnum<AssetCondition>(request.Condition, out _))
        {
            return HiveApiEndpoints.ValidationProblem($"Unsupported AssetCondition '{request.Condition}'.");
        }

        if (!TryParseEnum<AssetSerialProvenance>(request.SerialProvenance, out _))
        {
            return HiveApiEndpoints.ValidationProblem($"Unsupported AssetSerialProvenance '{request.SerialProvenance}'.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await assetRepository.CreateAssetAsync(
            request,
            actor.UserSid,
            nowUtc,
            AssetStatus.Draft,
            cancellationToken);

        if (result.Status == AssetMutationStatus.DuplicateAssetNumber || result.Asset is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Duplicate asset number",
                result.ErrorDetail ?? "Asset number is already registered.");
        }

        var created = RedactIfUnauthorized(actor, result.Asset);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "AssetCreated",
                "Asset",
                created.AssetId.ToString("D"),
                "Success",
                created.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    assetNumber = created.AssetNumber,
                    category = created.Category,
                    status = created.Status,
                    serialProvenance = created.SerialProvenance
                })),
            cancellationToken);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/assets/{created.AssetId:D}", created);
    }

    private static async Task<IResult> ListAssets(
        string? siteId,
        string? category,
        string? status,
        string? allocatedUserSid,
        HttpContext context,
        IAssetRepository assetRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice ||
            !actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor, HiveRole.Auditor, HiveRole.Examiner))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller role is not authorized to view assets.");
        }

        var normalizedSite = string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim();
        if (normalizedSite is not null && !actor.CanAccessSite(normalizedSite))
        {
            return HiveApiEndpoints.ForbiddenProblem($"Caller is not authorized to access site '{normalizedSite}'.");
        }

        var items = await assetRepository.ListAssetsAsync(
            normalizedSite,
            category,
            status,
            allocatedUserSid,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);

        var visible = items
            .Where(a => ScopeAuthorizationService.CanViewAssets(actor, a.SiteId, a.AllocatedUserSid))
            .Select(a => RedactSummaryIfUnauthorized(actor, a))
            .ToArray();

        return Results.Ok(visible);
    }

    private static async Task<IResult> GetAssetById(
        Guid id,
        HttpContext context,
        IAssetRepository assetRepository,
        CancellationToken cancellationToken)
    {
        var asset = await assetRepository.GetAssetDetailAsync(id, cancellationToken);
        if (asset is null)
        {
            return AssetNotFound(id);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewAssets(actor, asset.SiteId, asset.AllocatedUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view this asset.");
        }

        return Results.Ok(RedactIfUnauthorized(actor, asset));
    }

    private static async Task<IResult> TransitionAssetStatus(
        Guid id,
        TransitionAssetStatusRequest? request,
        HttpContext context,
        IAssetRepository assetRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await assetRepository.GetAssetDetailAsync(id, cancellationToken);
        if (existing is null)
        {
            return AssetNotFound(id);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageAssets(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage assets in this site.");
        }

        if (request is null ||
            string.IsNullOrWhiteSpace(request.TargetStatus) ||
            string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("TargetStatus and Reason are required.");
        }

        if (request.Reason.Trim().Length > MaxReasonLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Reason cannot exceed {MaxReasonLength} characters.");
        }

        if (!TryParseEnum<AssetStatus>(request.TargetStatus, out var targetStatus))
        {
            return HiveApiEndpoints.ValidationProblem($"Unsupported TargetStatus '{request.TargetStatus}'.");
        }

        AssetCondition? updatedCondition = null;
        if (!string.IsNullOrWhiteSpace(request.UpdatedCondition))
        {
            if (!TryParseEnum<AssetCondition>(request.UpdatedCondition, out var parsedCondition))
            {
                return HiveApiEndpoints.ValidationProblem($"Unsupported UpdatedCondition '{request.UpdatedCondition}'.");
            }

            updatedCondition = parsedCondition;
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await assetRepository.TransitionStatusAsync(
            id,
            targetStatus,
            request.Reason,
            request.ExpectedRowVersion,
            actor.UserSid,
            nowUtc,
            updatedCondition,
            cancellationToken);

        if (result.Status == AssetMutationStatus.NotFound || result.Asset is null)
        {
            return AssetNotFound(id);
        }

        if (result.Status == AssetMutationStatus.ConcurrencyConflict)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "RowVersion conflict",
                result.ErrorDetail);
        }

        if (result.Status == AssetMutationStatus.IllegalTransition)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Illegal asset lifecycle transition",
                result.ErrorDetail);
        }

        var updated = RedactIfUnauthorized(actor, result.Asset);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "AssetStatusChanged",
                "Asset",
                updated.AssetId.ToString("D"),
                "Success",
                updated.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    previousStatus = existing.Status,
                    newStatus = updated.Status,
                    reason = request.Reason.Trim(),
                    rowVersion = updated.RowVersion
                })),
            cancellationToken);

        return Results.Ok(updated);
    }

    private static async Task<IResult> TransferAsset(
        Guid id,
        TransferAssetRequest? request,
        HttpContext context,
        IAssetRepository assetRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await assetRepository.GetAssetDetailAsync(id, cancellationToken);
        if (existing is null)
        {
            return AssetNotFound(id);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageAssets(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage assets in this site.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Reason is required.");
        }

        if (request.Reason.Trim().Length > MaxReasonLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Reason cannot exceed {MaxReasonLength} characters.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await assetRepository.TransferAssetAsync(
            id,
            request.AssignedUserSid,
            request.AssignedDeviceId,
            request.NewLocationLabel,
            request.Reason,
            request.ExpectedRowVersion,
            actor.UserSid,
            nowUtc,
            cancellationToken);

        if (result.Status == AssetMutationStatus.NotFound || result.Asset is null)
        {
            return AssetNotFound(id);
        }

        if (result.Status == AssetMutationStatus.ConcurrencyConflict)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "RowVersion conflict",
                result.ErrorDetail);
        }

        if (result.Status == AssetMutationStatus.IllegalTransition)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Illegal asset transfer state",
                result.ErrorDetail);
        }

        var updated = RedactIfUnauthorized(actor, result.Asset);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "AssetTransferred",
                "Asset",
                updated.AssetId.ToString("D"),
                "Success",
                updated.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    previousUserSid = existing.AllocatedUserSid,
                    newUserSid = updated.AllocatedUserSid,
                    previousDeviceId = existing.LinkedDeviceId,
                    newDeviceId = updated.LinkedDeviceId,
                    previousLocation = existing.LocationLabel,
                    newLocation = updated.LocationLabel,
                    reason = request.Reason.Trim(),
                    rowVersion = updated.RowVersion
                })),
            cancellationToken);

        return Results.Ok(updated);
    }

    private static async Task<IResult> VerifyAsset(
        Guid id,
        VerifyAssetRequest? request,
        HttpContext context,
        IAssetRepository assetRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await assetRepository.GetAssetDetailAsync(id, cancellationToken);
        if (existing is null)
        {
            return AssetNotFound(id);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageAssets(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage assets in this site.");
        }

        if (request is null ||
            string.IsNullOrWhiteSpace(request.Condition) ||
            string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Condition and Reason are required.");
        }

        if (request.Reason.Trim().Length > MaxReasonLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Reason cannot exceed {MaxReasonLength} characters.");
        }

        if (!TryParseEnum<AssetCondition>(request.Condition, out var condition))
        {
            return HiveApiEndpoints.ValidationProblem($"Unsupported AssetCondition '{request.Condition}'.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await assetRepository.VerifyAssetAsync(
            id,
            condition,
            request.Reason,
            request.ExpectedRowVersion,
            actor.UserSid,
            nowUtc,
            request.NextVerificationDueUtc,
            cancellationToken);

        if (result.Status == AssetMutationStatus.NotFound || result.Asset is null)
        {
            return AssetNotFound(id);
        }

        if (result.Status == AssetMutationStatus.ConcurrencyConflict)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "RowVersion conflict",
                result.ErrorDetail);
        }

        var updated = RedactIfUnauthorized(actor, result.Asset);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "AssetVerified",
                "Asset",
                updated.AssetId.ToString("D"),
                "Success",
                updated.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    condition = updated.Condition,
                    nextVerificationDueUtc = updated.NextVerificationDueUtc,
                    verificationReportRef = request.VerificationReportRef,
                    reason = request.Reason.Trim(),
                    rowVersion = updated.RowVersion
                })),
            cancellationToken);

        return Results.Ok(updated);
    }

    private static async Task<IResult> RevokeAssetQr(
        Guid id,
        RevokeAssetQrRequest? request,
        HttpContext context,
        IAssetRepository assetRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await assetRepository.GetAssetDetailAsync(id, cancellationToken);
        if (existing is null)
        {
            return AssetNotFound(id);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageAssets(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage assets in this site.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Reason is required.");
        }

        if (request.Reason.Trim().Length > MaxReasonLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Reason cannot exceed {MaxReasonLength} characters.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await assetRepository.RevokeQrLabelAsync(
            id,
            request.Reason,
            request.ExpectedRowVersion,
            actor.UserSid,
            nowUtc,
            cancellationToken);

        if (result.Status == AssetMutationStatus.NotFound || result.Asset is null)
        {
            return AssetNotFound(id);
        }

        if (result.Status == AssetMutationStatus.ConcurrencyConflict)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "RowVersion conflict",
                result.ErrorDetail);
        }

        var updated = RedactIfUnauthorized(actor, result.Asset);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "AssetQrRevoked",
                "Asset",
                updated.AssetId.ToString("D"),
                "Success",
                updated.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    reason = request.Reason.Trim(),
                    rowVersion = updated.RowVersion
                })),
            cancellationToken);

        return Results.Ok(updated);
    }

    private static async Task<IResult> GetAssetQrPayload(
        Guid id,
        HttpContext context,
        IAssetRepository assetRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await assetRepository.GetAssetDetailAsync(id, cancellationToken);
        if (existing is null)
        {
            return AssetNotFound(id);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewAssets(actor, existing.SiteId, existing.AllocatedUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view QR payloads for this asset.");
        }

        if (existing.QrLabelRevoked)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status410Gone,
                "QR label revoked",
                $"The QR label for asset '{existing.AssetNumber}' has been revoked.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var opaqueUri = AssetQrPayloadFormatter.FormatOpaqueUri(existing.AssetId);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "AssetQrExported",
                "Asset",
                existing.AssetId.ToString("D"),
                "Success",
                existing.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    assetNumber = existing.AssetNumber,
                    opaqueUri
                })),
            cancellationToken);

        return Results.Ok(new AssetQrPayloadDto(
            existing.AssetId,
            existing.AssetNumber,
            opaqueUri,
            IsRevoked: false,
            nowUtc));
    }

    private static async Task<IResult> ReconcileDeviceAssets(
        Guid deviceId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        IFleetIntelligenceRepository fleetRepository,
        IAssetRepository assetRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var device = await deviceRepository.GetByIdAsync(deviceId, cancellationToken);
        if (device is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Workstation not found",
                $"Workstation '{deviceId:D}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageAssets(actor, device.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to reconcile assets in this site.");
        }

        var hardware = await fleetRepository.GetHardwareAsync(deviceId, maxChanges: 1, cancellationToken);
        if (hardware.LatestObservation is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "No hardware observation available",
                $"Workstation '{deviceId:D}' has not reported a hardware observation yet.");
        }

        var siteAssets = await assetRepository.ListAssetsAsync(
            siteId: device.SiteId,
            allSites: true,
            cancellationToken: cancellationToken);

        var candidate = AssetReconciliationEngine.EvaluateObservation(
            deviceId,
            hardware.LatestObservation,
            siteAssets);

        var nowUtc = timeProvider.GetUtcNow();
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "AssetReconciliationEvaluated",
                "Device",
                deviceId.ToString("D"),
                candidate.Outcome,
                device.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    reasonCode = candidate.ReasonCode,
                    matchedAssetId = candidate.MatchedAssetId,
                    requiresManualReview = candidate.RequiresManualReview
                })),
            cancellationToken);

        return Results.Ok(candidate);
    }

    private static AssetSummaryDto RedactSummaryIfUnauthorized(ActorIdentity actor, AssetSummaryDto summary) =>
        ScopeAuthorizationService.CanViewAssetSerialNumbers(actor, summary.SiteId)
            ? summary
            : summary with { SerialNumber = RedactedSerial };

    private static AssetDetailDto RedactIfUnauthorized(ActorIdentity actor, AssetDetailDto detail) =>
        ScopeAuthorizationService.CanViewAssetSerialNumbers(actor, detail.SiteId)
            ? detail
            : detail with { SerialNumber = RedactedSerial };

    private static bool TryParseEnum<TEnum>(string? value, out TEnum parsed) where TEnum : struct, Enum
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (int.TryParse(trimmed, out _))
        {
            return false;
        }

        return Enum.TryParse(trimmed, ignoreCase: true, out parsed) && Enum.IsDefined(parsed);
    }

    private static IResult AssetNotFound(Guid id) =>
        HiveApiEndpoints.Problem(
            StatusCodes.Status404NotFound,
            "Asset not found",
            $"Asset '{id:D}' was not found.");
}
