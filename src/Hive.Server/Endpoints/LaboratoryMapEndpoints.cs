using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Identity;
using Hive.Domain.Laboratory;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;

namespace Hive.Server.Endpoints;

public static class LaboratoryMapEndpoints
{
    private const int MaxReasonLength = 512;
    private const string RedactedSerial = "[REDACTED]";

    public static RouteGroupBuilder MapLaboratoryMapEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/laboratory/locations", CreateLocation)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/laboratory/locations", ListLocations)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/laboratory/floorplans", CreateFloorPlan)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/laboratory/floorplans", ListFloorPlans)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/laboratory/floorplans/{floorPlanId:guid}", GetFloorPlanDetail)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPut("/laboratory/floorplans/{floorPlanId:guid}/layout", SaveLayout)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/laboratory/floorplans/{floorPlanId:guid}/revert", RevertRevision)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/laboratory/floorplans/{floorPlanId:guid}/background", UploadBackground)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/laboratory/floorplans/{floorPlanId:guid}/background", GetBackground)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> CreateLocation(
        CreateLocationRequest? request,
        HttpContext context,
        ILaboratoryMapRepository mapRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null ||
            string.IsNullOrWhiteSpace(request.SiteId) ||
            string.IsNullOrWhiteSpace(request.Kind) ||
            string.IsNullOrWhiteSpace(request.Name) ||
            string.IsNullOrWhiteSpace(request.Code))
        {
            return HiveApiEndpoints.ValidationProblem("SiteId, Kind, Name, and Code are required.");
        }

        var siteId = request.SiteId.Trim();
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanEditLaboratoryMap(actor, siteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to edit laboratory locations in this site.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await mapRepository.CreateLocationAsync(request, nowUtc, cancellationToken);

        if (result.Status == LabMutationStatus.ValidationFailed)
        {
            return HiveApiEndpoints.ValidationProblem(result.ErrorDetail ?? "Location validation failed.");
        }

        if (result.Status == LabMutationStatus.DuplicateCode || result.Location is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Duplicate location code",
                result.ErrorDetail ?? "Location code already exists in this site.");
        }

        var created = result.Location;
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "LaboratoryLocationCreated",
                "LabLocation",
                created.LocationId.ToString("D"),
                "Success",
                created.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    kind = created.Kind,
                    code = created.Code,
                    name = created.Name,
                    parentLocationId = created.ParentLocationId
                })),
            cancellationToken);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/laboratory/locations/{created.LocationId:D}", created);
    }

    private static async Task<IResult> ListLocations(
        string? siteId,
        HttpContext context,
        ILaboratoryMapRepository mapRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!CanActorViewAnyLaboratoryMap(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller role is not authorized to view laboratory locations.");
        }

        var normalizedSite = string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim();
        if (normalizedSite is not null && !ScopeAuthorizationService.CanViewLaboratoryMap(actor, normalizedSite))
        {
            return HiveApiEndpoints.ForbiddenProblem($"Caller is not authorized to view laboratory map for site '{normalizedSite}'.");
        }

        var locations = await mapRepository.ListLocationsAsync(
            normalizedSite,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);

        var visible = locations
            .Where(l => ScopeAuthorizationService.CanViewLaboratoryMap(actor, l.SiteId))
            .ToArray();

        return Results.Ok(visible);
    }

    private static async Task<IResult> CreateFloorPlan(
        CreateFloorPlanRequest? request,
        HttpContext context,
        ILaboratoryMapRepository mapRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null ||
            string.IsNullOrWhiteSpace(request.SiteId) ||
            request.LocationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.Title))
        {
            return HiveApiEndpoints.ValidationProblem("SiteId, LocationId, and Title are required.");
        }

        if (request.CanvasWidth is < 100 or > 16384 || request.CanvasHeight is < 100 or > 16384)
        {
            return HiveApiEndpoints.ValidationProblem("CanvasWidth and CanvasHeight must be between 100 and 16384.");
        }

        if (request.GridSize is < 1 or > 500)
        {
            return HiveApiEndpoints.ValidationProblem("GridSize must be between 1 and 500.");
        }

        var siteId = request.SiteId.Trim();
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanEditLaboratoryMap(actor, siteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to create floor plans in this site.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await mapRepository.CreateFloorPlanAsync(request, nowUtc, cancellationToken);

        if (result.Status == LabMutationStatus.NotFound)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Location not found",
                result.ErrorDetail ?? $"Location '{request.LocationId:D}' was not found.");
        }

        if (result.Status == LabMutationStatus.ValidationFailed || result.Summary is null)
        {
            return HiveApiEndpoints.ValidationProblem(result.ErrorDetail ?? "Floor plan creation failed validation.");
        }

        var created = result.Summary;
        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "FloorPlanCreated",
                "FloorPlan",
                created.FloorPlanId.ToString("D"),
                "Success",
                created.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    locationId = created.LocationId,
                    title = created.Title,
                    canvasWidth = created.CanvasWidth,
                    canvasHeight = created.CanvasHeight
                })),
            cancellationToken);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/laboratory/floorplans/{created.FloorPlanId:D}", created);
    }

    private static async Task<IResult> ListFloorPlans(
        string? siteId,
        Guid? locationId,
        HttpContext context,
        ILaboratoryMapRepository mapRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!CanActorViewAnyLaboratoryMap(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller role is not authorized to view laboratory floor plans.");
        }

        var normalizedSite = string.IsNullOrWhiteSpace(siteId) ? null : siteId.Trim();
        if (normalizedSite is not null && !ScopeAuthorizationService.CanViewLaboratoryMap(actor, normalizedSite))
        {
            return HiveApiEndpoints.ForbiddenProblem($"Caller is not authorized to view floor plans for site '{normalizedSite}'.");
        }

        var plans = await mapRepository.ListFloorPlansAsync(
            normalizedSite,
            locationId,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);

        var visible = plans
            .Where(fp => ScopeAuthorizationService.CanViewLaboratoryMap(actor, fp.SiteId))
            .ToArray();

        return Results.Ok(visible);
    }

    private static async Task<IResult> GetFloorPlanDetail(
        Guid floorPlanId,
        HttpContext context,
        ILaboratoryMapRepository mapRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var summary = await mapRepository.GetFloorPlanSummaryAsync(floorPlanId, cancellationToken);
        if (summary is null)
        {
            return FloorPlanNotFound(floorPlanId);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewLaboratoryMap(actor, summary.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view this laboratory floor plan.");
        }

        var detail = await mapRepository.GetFloorPlanDetailAsync(floorPlanId, timeProvider.GetUtcNow(), cancellationToken);
        if (detail is null)
        {
            return FloorPlanNotFound(floorPlanId);
        }

        return Results.Ok(RedactDetailIfUnauthorized(actor, detail));
    }

    private static async Task<IResult> SaveLayout(
        Guid floorPlanId,
        SaveFloorPlanLayoutRequest? request,
        HttpContext context,
        ILaboratoryMapRepository mapRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await mapRepository.GetFloorPlanSummaryAsync(floorPlanId, cancellationToken);
        if (existing is null)
        {
            return FloorPlanNotFound(floorPlanId);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanEditLaboratoryMap(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to edit floor plans in this site.");
        }

        if (request is null || request.Placements is null)
        {
            return HiveApiEndpoints.ValidationProblem("Layout request and Placements collection are required.");
        }

        if (!string.IsNullOrWhiteSpace(request.ChangeSummary) && request.ChangeSummary.Trim().Length > MaxReasonLength)
        {
            return HiveApiEndpoints.ValidationProblem($"ChangeSummary cannot exceed {MaxReasonLength} characters.");
        }

        if (!PlacementCoordinateValidator.TryValidateBatch(request.Placements, out var validationError))
        {
            return HiveApiEndpoints.ValidationProblem(validationError ?? "Invalid asset placement coordinates.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await mapRepository.SaveLayoutAsync(
            floorPlanId,
            request,
            actor.UserSid,
            nowUtc,
            cancellationToken);

        if (result.Status == LabMutationStatus.NotFound)
        {
            return FloorPlanNotFound(floorPlanId);
        }

        if (result.Status == LabMutationStatus.ValidationFailed)
        {
            return HiveApiEndpoints.ValidationProblem(result.ErrorDetail ?? "Layout validation failed.");
        }

        if (result.Status == LabMutationStatus.ConcurrencyConflict)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "RowVersion conflict",
                result.ErrorDetail);
        }

        if (result.Status == LabMutationStatus.DuplicatePrimaryPlacement || result.Detail is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Duplicate active primary placement",
                result.ErrorDetail ?? "An asset already has an active primary placement on another floor plan.");
        }

        var detail = RedactDetailIfUnauthorized(actor, result.Detail);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "FloorPlanLayoutSaved",
                "FloorPlan",
                floorPlanId.ToString("D"),
                "Success",
                detail.Summary.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    revisionNumber = detail.Summary.CurrentRevisionNumber,
                    placementCount = detail.Placements.Count,
                    rowVersion = detail.Summary.RowVersion
                })),
            cancellationToken);

        return Results.Ok(detail);
    }

    private static async Task<IResult> RevertRevision(
        Guid floorPlanId,
        RevertFloorPlanRevisionRequest? request,
        HttpContext context,
        ILaboratoryMapRepository mapRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await mapRepository.GetFloorPlanSummaryAsync(floorPlanId, cancellationToken);
        if (existing is null)
        {
            return FloorPlanNotFound(floorPlanId);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanEditLaboratoryMap(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to revert floor plan revisions in this site.");
        }

        if (request is null || request.TargetRevisionNumber < 1 || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("TargetRevisionNumber (>= 1) and Reason are required.");
        }

        if (request.Reason.Trim().Length > MaxReasonLength)
        {
            return HiveApiEndpoints.ValidationProblem($"Reason cannot exceed {MaxReasonLength} characters.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var result = await mapRepository.RevertRevisionAsync(
            floorPlanId,
            request,
            actor.UserSid,
            nowUtc,
            cancellationToken);

        if (result.Status == LabMutationStatus.NotFound)
        {
            return FloorPlanNotFound(floorPlanId);
        }

        if (result.Status == LabMutationStatus.RevisionNotFound)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Floor plan revision not found",
                result.ErrorDetail ?? $"Revision {request.TargetRevisionNumber} was not found.");
        }

        if (result.Status == LabMutationStatus.ConcurrencyConflict)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "RowVersion conflict",
                result.ErrorDetail);
        }

        if (result.Status == LabMutationStatus.DuplicatePrimaryPlacement || result.Detail is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Duplicate active primary placement",
                result.ErrorDetail ?? "Cannot revert because an asset has an active primary placement on another floor plan.");
        }

        var detail = RedactDetailIfUnauthorized(actor, result.Detail);

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "FloorPlanRevisionReverted",
                "FloorPlan",
                floorPlanId.ToString("D"),
                "Success",
                detail.Summary.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    targetRevisionNumber = request.TargetRevisionNumber,
                    newRevisionNumber = detail.Summary.CurrentRevisionNumber,
                    reason = request.Reason.Trim(),
                    rowVersion = detail.Summary.RowVersion
                })),
            cancellationToken);

        return Results.Ok(detail);
    }

    private static async Task<IResult> UploadBackground(
        Guid floorPlanId,
        HttpContext context,
        ILaboratoryMapRepository mapRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await mapRepository.GetFloorPlanSummaryAsync(floorPlanId, cancellationToken);
        if (existing is null)
        {
            return FloorPlanNotFound(floorPlanId);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanEditLaboratoryMap(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to upload floor plan backgrounds in this site.");
        }

        if (!context.Request.HasFormContentType)
        {
            return HiveApiEndpoints.ValidationProblem("Floor plan background upload must use multipart/form-data.");
        }

        var form = await context.Request.ReadFormAsync(cancellationToken);
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file is null)
        {
            return HiveApiEndpoints.ValidationProblem("No background image file was provided in the multipart form field 'file'.");
        }

        if (file.Length <= 0 || file.Length > FloorPlanImageValidator.MaxImageBytes)
        {
            return HiveApiEndpoints.ValidationProblem(
                $"Floor plan background image must be between 1 byte and {FloorPlanImageValidator.MaxImageBytes} bytes.");
        }

        byte[] payloadBytes;
        await using (var stream = file.OpenReadStream())
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[16 * 1024];
            var totalRead = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > FloorPlanImageValidator.MaxImageBytes)
                {
                    return HiveApiEndpoints.ValidationProblem(
                        $"Floor plan background image must be between 1 byte and {FloorPlanImageValidator.MaxImageBytes} bytes.");
                }

                ms.Write(buffer, 0, read);
            }

            payloadBytes = ms.ToArray();
        }

        var validation = FloorPlanImageValidator.Validate(file.ContentType, payloadBytes);
        if (!validation.IsValid)
        {
            return HiveApiEndpoints.ValidationProblem(validation.RejectionReason ?? "Floor plan background image validation failed.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var updated = await mapRepository.SetBackgroundAsync(
            floorPlanId,
            payloadBytes,
            validation.NormalizedContentType,
            validation.WidthPx,
            validation.HeightPx,
            validation.Sha256Hex,
            nowUtc,
            cancellationToken);

        if (updated is null)
        {
            return FloorPlanNotFound(floorPlanId);
        }

        await auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actor.UserSid,
                "FloorPlanBackgroundUploaded",
                "FloorPlan",
                floorPlanId.ToString("D"),
                "Success",
                updated.SiteId,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(new
                {
                    contentType = validation.NormalizedContentType,
                    widthPx = validation.WidthPx,
                    heightPx = validation.HeightPx,
                    sha256 = validation.Sha256Hex,
                    byteLength = payloadBytes.Length
                })),
            cancellationToken);

        return Results.Ok(updated);
    }

    private static async Task<IResult> GetBackground(
        Guid floorPlanId,
        HttpContext context,
        ILaboratoryMapRepository mapRepository,
        CancellationToken cancellationToken)
    {
        var summary = await mapRepository.GetFloorPlanSummaryAsync(floorPlanId, cancellationToken);
        if (summary is null)
        {
            return FloorPlanNotFound(floorPlanId);
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewLaboratoryMap(actor, summary.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view this floor plan background.");
        }

        var background = await mapRepository.GetBackgroundAsync(floorPlanId, cancellationToken);
        if (background is null)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status404NotFound,
                "Floor plan background not found",
                $"Floor plan '{floorPlanId:D}' does not have a background image.");
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";

        return Results.File(background.Bytes, background.ContentType);
    }

    private static bool CanActorViewAnyLaboratoryMap(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor, HiveRole.Auditor, HiveRole.Examiner);

    private static FloorPlanDetailDto RedactDetailIfUnauthorized(ActorIdentity actor, FloorPlanDetailDto detail)
    {
        if (ScopeAuthorizationService.CanViewAssetSerialNumbers(actor, detail.Summary.SiteId))
        {
            return detail;
        }

        var redactedUnplaced = detail.UnplacedAssets
            .Select(a => a with { SerialNumber = RedactedSerial })
            .ToArray();

        return detail with { UnplacedAssets = redactedUnplaced };
    }

    private static IResult FloorPlanNotFound(Guid floorPlanId) =>
        HiveApiEndpoints.Problem(
            StatusCodes.Status404NotFound,
            "Floor plan not found",
            $"Floor plan '{floorPlanId:D}' was not found.");
}
