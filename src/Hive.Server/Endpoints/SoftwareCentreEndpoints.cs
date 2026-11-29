using System.Text.Json;
using Hive.Contracts;
using Hive.Domain.Audit;
using Hive.Domain.Deployments;
using Hive.Domain.Devices;
using Hive.Domain.Enrollment;
using Hive.Domain.Identity;
using Hive.Domain.Software;
using Hive.Domain.Support;
using Hive.Infrastructure.Repositories;
using Hive.Server.Authentication;
using Hive.Server.Middleware;
using Hive.Server.Services;
using Microsoft.Extensions.Options;

namespace Hive.Server.Endpoints;

public sealed class SoftwareCentreOptions
{
    public const string SectionName = "SoftwareCentre";

    public bool EnableSelfServiceExecution { get; set; }
}

public static class SoftwareCentreEndpoints
{
    private const int MaxCategoryLength = 128;
    private const int MaxDescriptionLength = 2048;
    private const int MaxNameLength = 160;
    private const int MaxReasonLength = 512;

    public static RouteGroupBuilder MapSoftwareCentreEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/software-centre/catalog", GetCatalog)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPut("/software-centre/products/{productId:guid}/catalog", UpsertCatalogMetadata)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPut("/software-centre/releases/{releaseId:guid}/metadata", UpsertReleaseMetadata)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPut("/software-centre/releases/{releaseId:guid}/dependencies", SetReleaseDependencies)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/software-centre/windows", ListMaintenanceWindows)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software-centre/windows", CreateMaintenanceWindow)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software-centre/windows/{windowId:guid}/deactivate", DeactivateMaintenanceWindow)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/software-centre/rings", ListRolloutRings)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPut("/software-centre/rings", UpsertRolloutRing)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software-centre/rings/{ringId:guid}/outcome", RecordRingOutcome)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software-centre/rings/{ringId:guid}/promote", PromoteRolloutRing)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/software-centre/requests", ListRequests)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software-centre/requests", CreateRequest)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software-centre/requests/{requestId:guid}/approve", ApproveRequest)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software-centre/requests/{requestId:guid}/reject", RejectRequest)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software-centre/requests/{requestId:guid}/defer", DeferRequest)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software-centre/requests/{requestId:guid}/execute", ExecuteRequest)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapPost("/software-centre/rollback", CreateRollbackRequest)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        api.MapGet("/software-centre/history", ListHistory)
            .RequireAuthorization(HiveAuthPolicies.UserOnly);

        return api;
    }

    private static async Task<IResult> GetCatalog(
        Guid? deviceId,
        string? search,
        string? category,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        ISoftwareCentreRepository centreRepository,
        IDeploymentRepository deploymentRepository,
        IFleetIntelligenceRepository fleetRepository,
        IOptions<SoftwareCentreOptions> centreOptionsAccessor,
        IOptions<PeerCacheOptions> peerCacheOptionsAccessor,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanViewSoftwareCatalogue(actor))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view the Software Centre catalogue.");
        }

        Device? targetDevice = null;
        int? observedOsBuild = null;
        DeviceInventoryRecord? deviceInventory = null;
        IReadOnlyList<SoftwareExemption> deviceExemptions = Array.Empty<SoftwareExemption>();

        if (deviceId.HasValue)
        {
            targetDevice = await deviceRepository.GetByIdAsync(deviceId.Value, cancellationToken);
            if (targetDevice is null)
            {
                return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{deviceId.Value}' was not found.");
            }

            if (!ScopeAuthorizationService.CanViewWorkstation(actor, targetDevice.SiteId, targetDevice.AssignedUserSid))
            {
                return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to inspect Software Centre applicability for this workstation.");
            }

            var osObs = await fleetRepository.GetOsObservationAsync(targetDevice.DeviceId, cancellationToken);
            observedOsBuild = osObs?.Observation.BuildNumber;
            deviceInventory = await softwareRepository.GetDeviceInventoryAsync(targetDevice.DeviceId, cancellationToken);
            deviceExemptions = await softwareRepository.ListExemptionsAsync(deviceId: targetDevice.DeviceId, cancellationToken: cancellationToken);
        }

        var nowUtc = timeProvider.GetUtcNow();
        var products = await softwareRepository.ListProductsAsync(cancellationToken);
        var releases = await softwareRepository.ListReleasesAsync(cancellationToken: cancellationToken);
        var catalogMetaMap = (await centreRepository.ListCatalogMetadataAsync(cancellationToken))
            .ToDictionary(m => m.ProductId);
        var releaseMetaMap = (await centreRepository.ListReleaseMetadataAsync(cancellationToken))
            .ToDictionary(m => m.ReleaseId);
        var dependencyMap = await centreRepository.GetAllReleaseDependenciesAsync(cancellationToken);

        var releasesByProduct = releases.GroupBy(r => r.ProductId).ToDictionary(g => g.Key, g => g.ToList());
        var signedLookup = new Dictionary<Guid, bool>(releases.Count);
        foreach (var rel in releases)
        {
            var envelope = await deploymentRepository.GetSignedManifestAsync(rel.ReleaseId, cancellationToken);
            signedLookup[rel.ReleaseId] = envelope is not null;
        }

        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var trimmedCategory = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        var entries = new List<SoftwareCentreCatalogEntryDto>(products.Count);

        foreach (var product in products)
        {
            catalogMetaMap.TryGetValue(product.ProductId, out var catMeta);
            var productCategory = catMeta?.Category ?? "General";
            var productDescription = catMeta?.Description ?? $"{product.Publisher} managed software.";

            if (trimmedCategory is not null &&
                !string.Equals(productCategory, trimmedCategory, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (trimmedSearch is not null &&
                !product.Name.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) &&
                !product.Publisher.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase) &&
                !productDescription.Contains(trimmedSearch, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            releasesByProduct.TryGetValue(product.ProductId, out var productReleases);
            productReleases ??= [];

            var activeApproved = ResolveActiveApprovedRelease(product, productReleases);

            var releaseViews = new List<SoftwareCentreReleaseViewDto>(productReleases.Count);
            foreach (var rel in productReleases.OrderByDescending(r => r.CreatedAtUtc))
            {
                releaseMetaMap.TryGetValue(rel.ReleaseId, out var relMeta);
                var isSigned = signedLookup.GetValueOrDefault(rel.ReleaseId);
                var isActive = activeApproved?.ReleaseId == rel.ReleaseId;
                var decision = SoftwareCentreEligibilityEvaluator.Evaluate(
                    rel,
                    relMeta,
                    catMeta,
                    isActiveApprovedRelease: isActive,
                    isSigned: isSigned,
                    observedOsBuild: observedOsBuild);

                dependencyMap.TryGetValue(rel.ReleaseId, out var deps);
                releaseViews.Add(new SoftwareCentreReleaseViewDto(
                    rel.ReleaseId,
                    rel.ProductId,
                    rel.VersionRaw,
                    rel.ApprovalState.ToString(),
                    isActive,
                    !isActive,
                    relMeta?.IsHistoricalInstallAllowed ?? false,
                    relMeta?.IsProhibited ?? false,
                    relMeta?.ProhibitedReason,
                    isSigned,
                    relMeta?.InstallerType ?? "Unspecified",
                    relMeta?.PackageSizeBytes ?? 0,
                    relMeta?.RebootAllowed ?? false,
                    relMeta?.MinOsBuild,
                    relMeta?.ReleaseNotesPlain ?? string.Empty,
                    rel.ValidationReference,
                    deps ?? Array.Empty<Guid>(),
                    relMeta?.RollbackTargetReleaseId,
                    relMeta?.MigrationNotes,
                    decision.IsEligibleForSelfService,
                    decision.ReasonCode,
                    decision.Message,
                    rel.ApprovedAtUtc,
                    rel.WithdrawnAtUtc));
            }

            string? installedVersionRaw = null;
            string? complianceStatus = null;
            if (targetDevice is not null)
            {
                var matching = (deviceInventory?.Items ?? Array.Empty<DeviceSoftwareInstallation>())
                    .Where(i => SoftwareComplianceEvaluator.MatchesProduct(i, product))
                    .ToArray();
                var eval = SoftwareComplianceEvaluator.Evaluate(
                    targetDevice.DeviceId,
                    product,
                    activeApproved,
                    matching,
                    deviceInventory?.IsComplete ?? false,
                    deviceExemptions,
                    nowUtc);
                installedVersionRaw = eval.ObservedVersionRaw;
                complianceStatus = eval.Status.ToString();
            }

            entries.Add(new SoftwareCentreCatalogEntryDto(
                product.ProductId,
                product.Name,
                product.Publisher,
                productCategory,
                productDescription,
                catMeta?.InternalSupportRef,
                catMeta?.SelfServiceEnabled ?? true,
                catMeta?.LicenceEntitlementLimit,
                catMeta?.LicenceEntitlementUsed ?? 0,
                product.VersionScheme.ToString(),
                product.ProtectedProcessNames,
                releaseViews,
                installedVersionRaw,
                complianceStatus));
        }

        var response = new SoftwareCentreCatalogResponse(
            new SoftwareCentreFeatureStatusDto(
                centreOptionsAccessor.Value.EnableSelfServiceExecution,
                peerCacheOptionsAccessor.Value.Enabled),
            entries,
            nowUtc);

        return Results.Ok(response);
    }

    private static async Task<IResult> UpsertCatalogMetadata(
        Guid productId,
        UpsertCatalogMetadataRequest? request,
        HttpContext context,
        ISoftwareRepository softwareRepository,
        ISoftwareCentreRepository centreRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageSoftwareCentreCatalog(actor, "*"))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage Software Centre catalogue metadata.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Category) || string.IsNullOrWhiteSpace(request.Description))
        {
            return HiveApiEndpoints.ValidationProblem("Category and Description are required.");
        }

        if (request.LicenceEntitlementLimit is <= 0)
        {
            return HiveApiEndpoints.ValidationProblem("LicenceEntitlementLimit must be positive when specified.");
        }

        var product = await softwareRepository.GetProductByIdAsync(productId, cancellationToken);
        if (product is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Product not found", $"Software product '{productId}' was not found.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var stored = await centreRepository.UpsertCatalogMetadataAsync(
            new SoftwareCatalogMetadata(
                productId,
                BoundString(request.Category, MaxCategoryLength),
                BoundString(request.Description, MaxDescriptionLength),
                string.IsNullOrWhiteSpace(request.InternalSupportRef) ? null : BoundString(request.InternalSupportRef, MaxNameLength),
                request.SelfServiceEnabled,
                request.LicenceEntitlementLimit,
                LicenceEntitlementUsed: 0,
                nowUtc),
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "SoftwareCentreCatalogUpdated",
            "SoftwareProduct",
            productId.ToString("D"),
            "Success",
            nowUtc,
            new { stored.Category, stored.SelfServiceEnabled, stored.LicenceEntitlementLimit },
            cancellationToken);

        return Results.Ok(stored);
    }

    private static async Task<IResult> UpsertReleaseMetadata(
        Guid releaseId,
        UpsertReleaseMetadataRequest? request,
        HttpContext context,
        ISoftwareRepository softwareRepository,
        ISoftwareCentreRepository centreRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageSoftwareCentreCatalog(actor, "*"))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to update Software Centre release metadata.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.InstallerType) || request.PackageSizeBytes < 0)
        {
            return HiveApiEndpoints.ValidationProblem("Valid InstallerType and non-negative PackageSizeBytes are required.");
        }

        var release = await softwareRepository.GetReleaseByIdAsync(releaseId, cancellationToken);
        if (release is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Release not found", $"Software release '{releaseId}' was not found.");
        }

        var (notesValid, sanitizedNotes, notesReason) = ReleaseNotesSanitizer.Sanitize(request.ReleaseNotesPlain);
        if (!notesValid)
        {
            return HiveApiEndpoints.ValidationProblem($"Release notes rejected ({notesReason}): only plain text without HTML, scripts, or external URLs is allowed.");
        }

        string? sanitizedMigration = null;
        if (!string.IsNullOrWhiteSpace(request.MigrationNotes))
        {
            var (migValid, migText, migReason) = ReleaseNotesSanitizer.Sanitize(request.MigrationNotes);
            if (!migValid)
            {
                return HiveApiEndpoints.ValidationProblem($"Migration notes rejected ({migReason}).");
            }

            sanitizedMigration = migText;
        }

        var nowUtc = timeProvider.GetUtcNow();
        var stored = await centreRepository.UpsertReleaseMetadataAsync(
            new SoftwareReleaseMetadata(
                releaseId,
                sanitizedNotes,
                request.IsHistoricalInstallAllowed,
                request.IsProhibited,
                string.IsNullOrWhiteSpace(request.ProhibitedReason) ? null : BoundString(request.ProhibitedReason, MaxReasonLength),
                BoundString(request.InstallerType, 32),
                request.PackageSizeBytes,
                request.RebootAllowed,
                request.MinOsBuild,
                request.RollbackTargetReleaseId,
                sanitizedMigration,
                nowUtc),
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "SoftwareCentreReleaseMetadataUpdated",
            "SoftwareRelease",
            releaseId.ToString("D"),
            "Success",
            nowUtc,
            new { stored.InstallerType, stored.IsProhibited, stored.IsHistoricalInstallAllowed, stored.RebootAllowed },
            cancellationToken);

        return Results.Ok(stored);
    }

    private static async Task<IResult> SetReleaseDependencies(
        Guid releaseId,
        SetReleaseDependenciesRequest? request,
        HttpContext context,
        ISoftwareRepository softwareRepository,
        ISoftwareCentreRepository centreRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageSoftwareCentreCatalog(actor, "*"))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to configure release dependencies.");
        }

        if (request is null || request.DependsOnReleaseIds is null)
        {
            return HiveApiEndpoints.ValidationProblem("DependsOnReleaseIds list is required.");
        }

        var allReleases = (await softwareRepository.ListReleasesAsync(cancellationToken: cancellationToken))
            .ToDictionary(r => r.ReleaseId);
        if (!allReleases.ContainsKey(releaseId))
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Release not found", $"Software release '{releaseId}' was not found.");
        }

        var existingDeps = new Dictionary<Guid, IReadOnlyList<Guid>>(
            await centreRepository.GetAllReleaseDependenciesAsync(cancellationToken))
        {
            [releaseId] = request.DependsOnReleaseIds
        };

        var metadataMap = (await centreRepository.ListReleaseMetadataAsync(cancellationToken))
            .ToDictionary(m => m.ReleaseId);

        var plan = DependencyGraphEvaluator.BuildExecutionPlan(releaseId, existingDeps, allReleases, metadataMap);
        if (!plan.IsValid)
        {
            return HiveApiEndpoints.ValidationProblem($"{plan.ReasonCode}: {plan.Message}");
        }

        await centreRepository.SetReleaseDependenciesAsync(releaseId, request.DependsOnReleaseIds, cancellationToken);

        var nowUtc = timeProvider.GetUtcNow();
        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "SoftwareReleaseDependenciesUpdated",
            "SoftwareRelease",
            releaseId.ToString("D"),
            "Success",
            nowUtc,
            new { dependsOnCount = request.DependsOnReleaseIds.Count },
            cancellationToken);

        return Results.Ok(new DependencyPlanDto(releaseId, plan.OrderedReleaseIds, true, plan.ReasonCode, plan.Message));
    }

    private static async Task<IResult> ListMaintenanceWindows(
        string? siteId,
        HttpContext context,
        ISoftwareCentreRepository centreRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || actor.Roles.Count == 0)
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view maintenance windows.");
        }

        if (!string.IsNullOrWhiteSpace(siteId) && !actor.CanAccessSite(siteId.Trim()))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller does not have access to the requested site.");
        }

        var windows = await centreRepository.ListMaintenanceWindowsAsync(
            siteId,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);
        return Results.Ok(windows.Select(ToWindowDto).ToArray());
    }

    private static async Task<IResult> CreateMaintenanceWindow(
        CreateMaintenanceWindowRequest? request,
        HttpContext context,
        ISoftwareCentreRepository centreRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.SiteId) || string.IsNullOrWhiteSpace(request.Name))
        {
            return HiveApiEndpoints.ValidationProblem("SiteId and Name are required.");
        }

        var siteId = request.SiteId.Trim();
        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageSoftwareCentreCatalog(actor, siteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to create maintenance windows for this site.");
        }

        var (isValid, reasonCode, message) = MaintenanceWindowValidator.ValidateDefinition(request.StartsAtUtc, request.EndsAtUtc);
        if (!isValid)
        {
            return HiveApiEndpoints.ValidationProblem($"{reasonCode}: {message}");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var window = await centreRepository.CreateMaintenanceWindowAsync(
            new MaintenanceWindow(
                Guid.NewGuid(),
                siteId,
                BoundString(request.Name, MaxNameLength),
                request.StartsAtUtc,
                request.EndsAtUtc,
                IsActive: true,
                actor.UserSid,
                nowUtc),
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "MaintenanceWindowCreated",
            "MaintenanceWindow",
            window.WindowId.ToString("D"),
            "Success",
            nowUtc,
            new { window.SiteId, window.StartsAtUtc, window.EndsAtUtc },
            cancellationToken);

        return Results.Created($"{ProtocolConstants.ApiPrefix}/software-centre/windows/{window.WindowId:D}", ToWindowDto(window));
    }

    private static async Task<IResult> DeactivateMaintenanceWindow(
        Guid windowId,
        HttpContext context,
        ISoftwareCentreRepository centreRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        var existing = await centreRepository.GetMaintenanceWindowAsync(windowId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Maintenance window not found", $"Window '{windowId}' was not found.");
        }

        if (!ScopeAuthorizationService.CanManageSoftwareCentreCatalog(actor, existing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to deactivate maintenance windows for this site.");
        }

        var updated = await centreRepository.DeactivateMaintenanceWindowAsync(windowId, cancellationToken);
        var nowUtc = timeProvider.GetUtcNow();
        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "MaintenanceWindowDeactivated",
            "MaintenanceWindow",
            windowId.ToString("D"),
            "Success",
            nowUtc,
            new { existing.SiteId },
            cancellationToken);

        return Results.Ok(ToWindowDto(updated!));
    }

    private static async Task<IResult> ListRolloutRings(
        string? siteId,
        Guid? releaseId,
        HttpContext context,
        ISoftwareCentreRepository centreRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || actor.Roles.Count == 0)
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view rollout rings.");
        }

        if (!string.IsNullOrWhiteSpace(siteId) && !actor.CanAccessSite(siteId.Trim()))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller does not have access to the requested site.");
        }

        var rings = await centreRepository.ListRolloutRingsAsync(
            siteId,
            releaseId,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);
        return Results.Ok(rings.Select(ToRingDto).ToArray());
    }

    private static async Task<IResult> UpsertRolloutRing(
        UpsertSoftwareRolloutRingRequest? request,
        HttpContext context,
        ISoftwareRepository softwareRepository,
        ISoftwareCentreRepository centreRepository,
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
        if (!ScopeAuthorizationService.CanManageSoftwareCentreCatalog(actor, siteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to manage rollout rings for this site.");
        }

        if (!Enum.TryParse<SoftwareRolloutRingStage>(request.Stage?.Trim(), ignoreCase: true, out var stage) ||
            !Enum.IsDefined(stage))
        {
            return HiveApiEndpoints.ValidationProblem("Stage must be one of LabPilot, Limited, or Broader.");
        }

        var (cfgValid, cfgReason, cfgMsg) = SoftwareRolloutRingEvaluator.ValidateConfiguration(
            request.MaxConcurrentInstalls,
            request.MaxBandwidthKbps,
            request.MaxFailurePercent);
        if (!cfgValid)
        {
            return HiveApiEndpoints.ValidationProblem($"{cfgReason}: {cfgMsg}");
        }

        var release = await softwareRepository.GetReleaseByIdAsync(request.ReleaseId, cancellationToken);
        if (release is null || release.ProductId != request.ProductId)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Release not found", "Release does not exist for the specified product.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var ring = await centreRepository.UpsertRolloutRingAsync(
            new SoftwareRolloutRing(
                Guid.NewGuid(),
                siteId,
                request.ProductId,
                request.ReleaseId,
                stage,
                SoftwareRingStatus.Active,
                request.MaxConcurrentInstalls,
                request.MaxBandwidthKbps,
                request.MaxFailurePercent,
                ActiveCount: 0,
                SucceededCount: 0,
                FailedCount: 0,
                PauseReason: null,
                nowUtc),
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "SoftwareRolloutRingConfigured",
            "SoftwareRolloutRing",
            ring.RingId.ToString("D"),
            "Success",
            nowUtc,
            new { ring.SiteId, ring.ReleaseId, Stage = ring.Stage.ToString(), ring.MaxConcurrentInstalls },
            cancellationToken);

        return Results.Ok(ToRingDto(ring));
    }

    private static async Task<IResult> RecordRingOutcome(
        Guid ringId,
        RecordRingOutcomeRequest? request,
        HttpContext context,
        ISoftwareCentreRepository centreRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return HiveApiEndpoints.ValidationProblem("Outcome payload is required.");
        }

        var ring = await centreRepository.GetRolloutRingByIdAsync(ringId, cancellationToken);
        if (ring is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Rollout ring not found", $"Rollout ring '{ringId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageSoftwareCentreCatalog(actor, ring.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to record outcomes for this rollout ring.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var updated = SoftwareRolloutRingEvaluator.ApplyOutcomeAndEvaluateAutoPause(ring, request.Succeeded, nowUtc);
        updated = await centreRepository.UpsertRolloutRingAsync(updated, cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            updated.Status == SoftwareRingStatus.Paused ? "SoftwareRolloutRingAutoPaused" : "SoftwareRolloutRingOutcomeRecorded",
            "SoftwareRolloutRing",
            ringId.ToString("D"),
            updated.Status == SoftwareRingStatus.Paused ? "Paused" : "Success",
            nowUtc,
            new { request.Succeeded, updated.SucceededCount, updated.FailedCount, Status = updated.Status.ToString() },
            cancellationToken);

        return Results.Ok(ToRingDto(updated));
    }

    private static async Task<IResult> PromoteRolloutRing(
        Guid ringId,
        HttpContext context,
        ISoftwareCentreRepository centreRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var currentRing = await centreRepository.GetRolloutRingByIdAsync(ringId, cancellationToken);
        if (currentRing is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Rollout ring not found", $"Rollout ring '{ringId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanManageSoftwareCentreCatalog(actor, currentRing.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to promote rollout rings for this site.");
        }

        var allRings = await centreRepository.ListRolloutRingsAsync(
            currentRing.SiteId,
            currentRing.ReleaseId,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);

        SoftwareRolloutRing? priorStage = currentRing.Stage == SoftwareRolloutRingStage.Limited
            ? allRings.FirstOrDefault(r => r.ProductId == currentRing.ProductId && r.Stage == SoftwareRolloutRingStage.LabPilot)
            : null;

        var decision = SoftwareRolloutRingEvaluator.CanPromote(currentRing, priorStage);
        if (!decision.Allowed)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Rollout ring promotion blocked",
                $"{decision.ReasonCode}: {decision.Message}");
        }

        var nextStage = currentRing.Stage == SoftwareRolloutRingStage.LabPilot
            ? SoftwareRolloutRingStage.Limited
            : SoftwareRolloutRingStage.Broader;

        var nowUtc = timeProvider.GetUtcNow();
        var promoted = await centreRepository.UpsertRolloutRingAsync(
            new SoftwareRolloutRing(
                Guid.NewGuid(),
                currentRing.SiteId,
                currentRing.ProductId,
                currentRing.ReleaseId,
                nextStage,
                SoftwareRingStatus.Active,
                currentRing.MaxConcurrentInstalls,
                currentRing.MaxBandwidthKbps,
                currentRing.MaxFailurePercent,
                ActiveCount: 0,
                SucceededCount: 0,
                FailedCount: 0,
                PauseReason: null,
                nowUtc),
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actor.UserSid,
            "SoftwareRolloutRingPromoted",
            "SoftwareRolloutRing",
            promoted.RingId.ToString("D"),
            "Success",
            nowUtc,
            new { From = currentRing.Stage.ToString(), To = nextStage.ToString() },
            cancellationToken);

        return Results.Ok(new RingPromotionResultDto(true, decision.ReasonCode, decision.Message, ToRingDto(promoted)));
    }

    private static async Task<IResult> ListRequests(
        string? siteId,
        Guid? deviceId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareCentreRepository centreRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || actor.Roles.Count == 0)
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to list Software Centre requests.");
        }

        if (!string.IsNullOrWhiteSpace(siteId) && !actor.CanAccessSite(siteId.Trim()))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller does not have access to the requested site.");
        }

        if (deviceId.HasValue)
        {
            var dev = await deviceRepository.GetByIdAsync(deviceId.Value, cancellationToken);
            if (dev is null)
            {
                return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{deviceId.Value}' was not found.");
            }

            if (!ScopeAuthorizationService.CanViewWorkstation(actor, dev.SiteId, dev.AssignedUserSid))
            {
                return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view requests for this workstation.");
            }
        }

        var canViewSiteWide = actor.HasAnyRole(
            HiveRole.Supervisor,
            HiveRole.SoftwareAdmin,
            HiveRole.SoftwareApprover,
            HiveRole.Administrator,
            HiveRole.Auditor);

        var requests = await centreRepository.ListRequestsAsync(
            siteId,
            deviceId,
            requestedBySid: canViewSiteWide ? null : actor.UserSid,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);

        return Results.Ok(requests.Select(ToRequestDto).ToArray());
    }

    private static async Task<IResult> CreateRequest(
        CreateSoftwareCentreRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        ISoftwareCentreRepository centreRepository,
        IDeploymentRepository deploymentRepository,
        IFleetIntelligenceRepository fleetRepository,
        ISupportRepository supportRepository,
        DeploymentControlState deploymentControlState,
        IOptions<SoftwareCentreOptions> centreOptionsAccessor,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null || request.DeviceId == Guid.Empty || request.ProductId == Guid.Empty || request.ReleaseId == Guid.Empty)
        {
            return HiveApiEndpoints.ValidationProblem("DeviceId, ProductId, and ReleaseId are required.");
        }

        var actor = context.User.ToActorIdentity();
        var device = await deviceRepository.GetByIdAsync(request.DeviceId, cancellationToken);
        if (device is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{request.DeviceId}' was not found.");
        }

        if (!ScopeAuthorizationService.CanRequestSelfServiceInstall(actor, device.SiteId, device.AssignedUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to request software installation for this workstation.");
        }

        var product = await softwareRepository.GetProductByIdAsync(request.ProductId, cancellationToken);
        var release = await softwareRepository.GetReleaseByIdAsync(request.ReleaseId, cancellationToken);
        if (product is null || release is null || release.ProductId != product.ProductId)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Release not found", "Software product or release was not found.");
        }

        var idempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : BoundString(request.IdempotencyKey, 128);
        if (idempotencyKey is not null)
        {
            var existingForUser = await centreRepository.ListRequestsAsync(
                device.SiteId,
                device.DeviceId,
                actor.UserSid,
                actor.AllowedSiteIds,
                actor.AllSitesAccess,
                cancellationToken);
            var replay = existingForUser.FirstOrDefault(r =>
                r.ReleaseId == release.ReleaseId &&
                string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (replay is not null)
            {
                return Results.Ok(ToRequestDto(replay));
            }
        }

        var nowUtc = timeProvider.GetUtcNow();
        var allReleases = (await softwareRepository.ListReleasesAsync(cancellationToken: cancellationToken))
            .ToDictionary(r => r.ReleaseId);
        var releaseMetaMap = (await centreRepository.ListReleaseMetadataAsync(cancellationToken))
            .ToDictionary(m => m.ReleaseId);
        var dependencyMap = await centreRepository.GetAllReleaseDependenciesAsync(cancellationToken);

        var depPlan = DependencyGraphEvaluator.BuildExecutionPlan(release.ReleaseId, dependencyMap, allReleases, releaseMetaMap);
        if (!depPlan.IsValid)
        {
            return HiveApiEndpoints.ValidationProblem($"{depPlan.ReasonCode}: {depPlan.Message}");
        }

        MaintenanceWindow? window = null;
        if (request.MaintenanceWindowId.HasValue)
        {
            window = await centreRepository.GetMaintenanceWindowAsync(request.MaintenanceWindowId.Value, cancellationToken);
            var winCheck = MaintenanceWindowValidator.EvaluateForScheduling(window, device.SiteId, nowUtc);
            if (!winCheck.Allowed)
            {
                return HiveApiEndpoints.Problem(
                    StatusCodes.Status409Conflict,
                    "Maintenance window invalid",
                    $"{winCheck.ReasonCode}: {winCheck.Message}");
            }
        }

        var productReleases = allReleases.Values.Where(r => r.ProductId == product.ProductId);
        var activeApproved = ResolveActiveApprovedRelease(product, productReleases);

        releaseMetaMap.TryGetValue(release.ReleaseId, out var releaseMetadata);
        var catalogMetadata = await centreRepository.GetCatalogMetadataAsync(product.ProductId, cancellationToken);
        var signedManifest = await deploymentRepository.GetSignedManifestAsync(release.ReleaseId, cancellationToken);
        var osObs = await fleetRepository.GetOsObservationAsync(device.DeviceId, cancellationToken);

        var eligibility = SoftwareCentreEligibilityEvaluator.Evaluate(
            release,
            releaseMetadata,
            catalogMetadata,
            isActiveApprovedRelease: activeApproved?.ReleaseId == release.ReleaseId,
            isSigned: signedManifest is not null,
            observedOsBuild: osObs?.Observation.BuildNumber);

        if (!eligibility.IsEligibleForSelfService && !eligibility.RequiresApproval)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Release ineligible for Software Centre",
                $"{eligibility.ReasonCode}: {eligibility.Message}");
        }

        if (eligibility.RequiresApproval)
        {
            Guid? supportTicketId = null;
            if (request.CreateSupportTicketIfApprovalRequired)
            {
                var ticketResult = await supportRepository.CreateTicketAsync(
                    new CreateSupportTicketRequest(
                        device.SiteId,
                        nameof(SupportTicketType.SoftwareRequest),
                        nameof(SupportTicketSeverity.Medium),
                        $"Software approval request: {product.Name} {release.VersionRaw}",
                        string.IsNullOrWhiteSpace(request.Justification)
                            ? $"Software Centre request for {product.Name} {release.VersionRaw} on {device.Hostname} ({eligibility.ReasonCode})."
                            : BoundString(request.Justification, MaxReasonLength),
                        DeviceId: device.DeviceId),
                    actor.UserSid,
                    actor.DisplayName,
                    sanitizedBundle: null,
                    nowUtc,
                    cancellationToken);
                supportTicketId = ticketResult.Ticket?.TicketId;
            }

            var approvalReq = new SoftwareCentreRequestRecord(
                Guid.NewGuid(),
                device.SiteId,
                device.DeviceId,
                product.ProductId,
                release.ReleaseId,
                SoftwareRequestKind.ApprovalRequest,
                SoftwareRequestState.PendingApproval,
                actor.UserSid,
                idempotencyKey,
                request.MaintenanceWindowId,
                DeferredUntilUtc: null,
                LinkedDeploymentJobId: null,
                LinkedDeploymentTargetId: null,
                LinkedSupportTicketId: supportTicketId,
                RollbackFromReleaseId: null,
                MigrationNotes: null,
                depPlan.OrderedReleaseIds,
                eligibility.ReasonCode,
                eligibility.Message,
                ApprovedBySid: null,
                ApprovedAtUtc: null,
                nowUtc,
                nowUtc);

            var (createdApproval, _) = await centreRepository.CreateRequestAsync(approvalReq, cancellationToken);
            await RecordHistoryAndAuditAsync(
                centreRepository,
                auditRepository,
                context,
                createdApproval,
                "SoftwareCentreApprovalRequested",
                actor.UserSid,
                nowUtc,
                cancellationToken);

            return Results.Created(
                $"{ProtocolConstants.ApiPrefix}/software-centre/requests/{createdApproval.RequestId:D}",
                ToRequestDto(createdApproval));
        }

        if (!centreOptionsAccessor.Value.EnableSelfServiceExecution)
        {
            return HiveApiEndpoints.ForbiddenProblem("software_centre_self_service_disabled: Self-service deployment execution is disabled by policy.");
        }

        var ringCheck = await CheckRingAdmissionAsync(centreRepository, device.SiteId, product.ProductId, release.ReleaseId, actor, nowUtc, cancellationToken);
        if (!ringCheck.Allowed)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Rollout ring admission blocked",
                $"{ringCheck.ReasonCode}: {ringCheck.Message}");
        }

        if (catalogMetadata?.LicenceEntitlementLimit is int limit)
        {
            var reserved = await centreRepository.TryReserveLicenceSeatAsync(product.ProductId, nowUtc, cancellationToken);
            if (reserved is not null && reserved.LicenceEntitlementUsed > limit)
            {
                return HiveApiEndpoints.Problem(
                    StatusCodes.Status409Conflict,
                    "Licence entitlement exhausted",
                    "licence_entitlement_exhausted: No available seats remain.");
            }
        }

        if (window is not null && nowUtc < window.StartsAtUtc)
        {
            var scheduled = new SoftwareCentreRequestRecord(
                Guid.NewGuid(),
                device.SiteId,
                device.DeviceId,
                product.ProductId,
                release.ReleaseId,
                SoftwareRequestKind.SelfServiceInstall,
                SoftwareRequestState.Scheduled,
                actor.UserSid,
                idempotencyKey,
                window.WindowId,
                DeferredUntilUtc: window.StartsAtUtc,
                LinkedDeploymentJobId: null,
                LinkedDeploymentTargetId: null,
                LinkedSupportTicketId: null,
                RollbackFromReleaseId: null,
                MigrationNotes: null,
                depPlan.OrderedReleaseIds,
                "scheduled_for_maintenance_window",
                $"Scheduled for maintenance window '{window.Name}' ({window.StartsAtUtc:u} - {window.EndsAtUtc:u}).",
                ApprovedBySid: null,
                ApprovedAtUtc: null,
                nowUtc,
                nowUtc);

            var (createdScheduled, _) = await centreRepository.CreateRequestAsync(scheduled, cancellationToken);
            await RecordHistoryAndAuditAsync(
                centreRepository,
                auditRepository,
                context,
                createdScheduled,
                "SoftwareCentreInstallScheduled",
                actor.UserSid,
                nowUtc,
                cancellationToken);

            return Results.Created(
                $"{ProtocolConstants.ApiPrefix}/software-centre/requests/{createdScheduled.RequestId:D}",
                ToRequestDto(createdScheduled));
        }

        return await DispatchImmediateOrDeferredAsync(
            context,
            device,
            product,
            release,
            SoftwareRequestKind.SelfServiceInstall,
            idempotencyKey,
            window?.WindowId,
            rollbackFromReleaseId: null,
            migrationNotes: null,
            depPlan.OrderedReleaseIds,
            actor.UserSid,
            approvedBySid: null,
            approvedAtUtc: null,
            ringCheck.UpdatedRing,
            centreRepository,
            deploymentRepository,
            deploymentControlState,
            auditRepository,
            nowUtc,
            cancellationToken);
    }

    private static async Task<IResult> ApproveRequest(
        Guid requestId,
        ApproveSoftwareCentreRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        ISoftwareCentreRepository centreRepository,
        IDeploymentRepository deploymentRepository,
        DeploymentControlState deploymentControlState,
        IOptions<SoftwareCentreOptions> centreOptionsAccessor,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await centreRepository.GetRequestByIdAsync(requestId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Request not found", $"Software Centre request '{requestId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanApproveSoftwareCentreRequest(actor, existing.SiteId, existing.RequestedBySid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to approve this request (self-approval is prohibited).");
        }

        if (existing.State != SoftwareRequestState.PendingApproval)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Invalid request state", $"Request is '{existing.State}', expected PendingApproval.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var effectiveWindowId = request?.MaintenanceWindowId ?? existing.MaintenanceWindowId;
        var nextState = SoftwareRequestState.Approved;
        Guid? linkedJobId = null;
        Guid? linkedTargetId = null;
        var reasonCode = "approved_for_deployment";
        var message = string.IsNullOrWhiteSpace(request?.Reason)
            ? "Request approved by authorized reviewer."
            : BoundString(request.Reason, MaxReasonLength);

        if (centreOptionsAccessor.Value.EnableSelfServiceExecution && !effectiveWindowId.HasValue)
        {
            var device = await deviceRepository.GetByIdAsync(existing.DeviceId, cancellationToken);
            var product = await softwareRepository.GetProductByIdAsync(existing.ProductId, cancellationToken);
            var release = await softwareRepository.GetReleaseByIdAsync(existing.ReleaseId, cancellationToken);
            if (device is not null && product is not null && release is not null &&
                !deploymentControlState.DeploymentsPaused &&
                device.EnrollmentState == EnrollmentState.Active &&
                !device.ProtectedModeActive)
            {
                (linkedJobId, linkedTargetId) = await DispatchTypedDeploymentAsync(
                    deploymentRepository,
                    device,
                    product,
                    release,
                    actor.UserSid,
                    nowUtc,
                    cancellationToken);
                nextState = SoftwareRequestState.QueuedForDeployment;
                reasonCode = "approved_and_queued";
            }
        }

        var updated = await centreRepository.UpdateRequestAsync(
            existing with
            {
                State = nextState,
                MaintenanceWindowId = effectiveWindowId,
                LinkedDeploymentJobId = linkedJobId,
                LinkedDeploymentTargetId = linkedTargetId,
                ReasonCode = reasonCode,
                Message = message,
                ApprovedBySid = actor.UserSid,
                ApprovedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            },
            cancellationToken);

        await RecordHistoryAndAuditAsync(
            centreRepository,
            auditRepository,
            context,
            updated!,
            "SoftwareCentreRequestApproved",
            actor.UserSid,
            nowUtc,
            cancellationToken);

        return Results.Ok(ToRequestDto(updated!));
    }

    private static async Task<IResult> RejectRequest(
        Guid requestId,
        RejectSoftwareCentreRequest? request,
        HttpContext context,
        ISoftwareCentreRepository centreRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("Rejection Reason is required.");
        }

        var existing = await centreRepository.GetRequestByIdAsync(requestId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Request not found", $"Software Centre request '{requestId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanApproveSoftwareCentreRequest(actor, existing.SiteId, existing.RequestedBySid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to reject this request.");
        }

        if (existing.State != SoftwareRequestState.PendingApproval)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Invalid request state", $"Request is '{existing.State}', expected PendingApproval.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var updated = await centreRepository.UpdateRequestAsync(
            existing with
            {
                State = SoftwareRequestState.Rejected,
                ReasonCode = "request_rejected",
                Message = BoundString(request.Reason, MaxReasonLength),
                ApprovedBySid = actor.UserSid,
                ApprovedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            },
            cancellationToken);

        await RecordHistoryAndAuditAsync(
            centreRepository,
            auditRepository,
            context,
            updated!,
            "SoftwareCentreRequestRejected",
            actor.UserSid,
            nowUtc,
            cancellationToken);

        return Results.Ok(ToRequestDto(updated!));
    }

    private static async Task<IResult> DeferRequest(
        Guid requestId,
        DeferSoftwareCentreRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareCentreRepository centreRepository,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("DeferredUntilUtc and Reason are required.");
        }

        var existing = await centreRepository.GetRequestByIdAsync(requestId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Request not found", $"Software Centre request '{requestId}' was not found.");
        }

        var device = await deviceRepository.GetByIdAsync(existing.DeviceId, cancellationToken);
        if (device is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{existing.DeviceId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanRequestSelfServiceInstall(actor, device.SiteId, device.AssignedUserSid))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to defer this Software Centre request.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (request.DeferredUntilUtc <= nowUtc)
        {
            return HiveApiEndpoints.ValidationProblem("DeferredUntilUtc must be in the future.");
        }

        var updated = await centreRepository.UpdateRequestAsync(
            existing with
            {
                State = SoftwareRequestState.Deferred,
                DeferredUntilUtc = request.DeferredUntilUtc,
                ReasonCode = "user_deferred",
                Message = BoundString(request.Reason, MaxReasonLength),
                UpdatedAtUtc = nowUtc
            },
            cancellationToken);

        await RecordHistoryAndAuditAsync(
            centreRepository,
            auditRepository,
            context,
            updated!,
            "SoftwareCentreRequestDeferred",
            actor.UserSid,
            nowUtc,
            cancellationToken);

        return Results.Ok(ToRequestDto(updated!));
    }

    private static async Task<IResult> ExecuteRequest(
        Guid requestId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        ISoftwareCentreRepository centreRepository,
        IDeploymentRepository deploymentRepository,
        IFleetIntelligenceRepository fleetRepository,
        DeploymentControlState deploymentControlState,
        IOptions<SoftwareCentreOptions> centreOptionsAccessor,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var existing = await centreRepository.GetRequestByIdAsync(requestId, cancellationToken);
        if (existing is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Request not found", $"Software Centre request '{requestId}' was not found.");
        }

        var device = await deviceRepository.GetByIdAsync(existing.DeviceId, cancellationToken);
        var product = await softwareRepository.GetProductByIdAsync(existing.ProductId, cancellationToken);
        var release = await softwareRepository.GetReleaseByIdAsync(existing.ReleaseId, cancellationToken);
        if (device is null || product is null || release is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Resource missing", "Target device, product, or release no longer exists.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanRequestSelfServiceInstall(actor, device.SiteId, device.AssignedUserSid) &&
            !ScopeAuthorizationService.CanManageSoftwareCentreCatalog(actor, device.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to execute this request.");
        }

        if (!centreOptionsAccessor.Value.EnableSelfServiceExecution)
        {
            return HiveApiEndpoints.ForbiddenProblem("software_centre_self_service_disabled: Self-service execution is disabled.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        if (existing.MaintenanceWindowId.HasValue)
        {
            var window = await centreRepository.GetMaintenanceWindowAsync(existing.MaintenanceWindowId.Value, cancellationToken);
            var execCheck = MaintenanceWindowValidator.EvaluateForExecution(
                window,
                device.SiteId,
                device.EnrollmentState == EnrollmentState.Active,
                device.ProtectedModeActive,
                nowUtc);

            if (!execCheck.Allowed)
            {
                if (string.Equals(execCheck.ReasonCode, "window_expired", StringComparison.Ordinal))
                {
                    var expiredReq = await centreRepository.UpdateRequestAsync(
                        existing with
                        {
                            State = SoftwareRequestState.Expired,
                            ReasonCode = execCheck.ReasonCode,
                            Message = execCheck.Message,
                            UpdatedAtUtc = nowUtc
                        },
                        cancellationToken);

                    await RecordHistoryAndAuditAsync(
                        centreRepository,
                        auditRepository,
                        context,
                        expiredReq!,
                        "SoftwareCentreWindowExpired",
                        actor.UserSid,
                        nowUtc,
                        cancellationToken);
                }

                return HiveApiEndpoints.Problem(
                    StatusCodes.Status409Conflict,
                    "Execution blocked",
                    $"{execCheck.ReasonCode}: {execCheck.Message}");
            }
        }
        else if (device.ProtectedModeActive)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Execution deferred",
                "protected_workload_active: Protected Forensic Work Mode is active.");
        }

        if (deploymentControlState.DeploymentsPaused)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Deployments emergency stopped",
                $"deployments_emergency_stopped: {deploymentControlState.PauseReason}");
        }

        var allReleases = (await softwareRepository.ListReleasesAsync(cancellationToken: cancellationToken))
            .ToDictionary(r => r.ReleaseId);
        var releaseMetaMap = (await centreRepository.ListReleaseMetadataAsync(cancellationToken))
            .ToDictionary(m => m.ReleaseId);
        var depMap = await centreRepository.GetAllReleaseDependenciesAsync(cancellationToken);
        var depPlan = DependencyGraphEvaluator.BuildExecutionPlan(release.ReleaseId, depMap, allReleases, releaseMetaMap);
        if (!depPlan.IsValid)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Dependency check failed", $"{depPlan.ReasonCode}: {depPlan.Message}");
        }

        var osObs = await fleetRepository.GetOsObservationAsync(device.DeviceId, cancellationToken);
        var activeApproved = ResolveActiveApprovedRelease(
            product,
            allReleases.Values.Where(r => r.ProductId == product.ProductId));
        releaseMetaMap.TryGetValue(release.ReleaseId, out var relMeta);
        var catMeta = await centreRepository.GetCatalogMetadataAsync(product.ProductId, cancellationToken);
        var signedManifest = await deploymentRepository.GetSignedManifestAsync(release.ReleaseId, cancellationToken);

        var eligibility = SoftwareCentreEligibilityEvaluator.Evaluate(
            release,
            relMeta,
            catMeta,
            isActiveApprovedRelease: activeApproved?.ReleaseId == release.ReleaseId,
            isSigned: signedManifest is not null,
            observedOsBuild: osObs?.Observation.BuildNumber);

        if (!eligibility.IsEligibleForSelfService && existing.State != SoftwareRequestState.Approved)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Release no longer eligible",
                $"{eligibility.ReasonCode}: {eligibility.Message}");
        }

        var (jobId, targetId) = await DispatchTypedDeploymentAsync(
            deploymentRepository,
            device,
            product,
            release,
            actor.UserSid,
            nowUtc,
            cancellationToken);

        var queued = await centreRepository.UpdateRequestAsync(
            existing with
            {
                State = SoftwareRequestState.QueuedForDeployment,
                LinkedDeploymentJobId = jobId,
                LinkedDeploymentTargetId = targetId,
                DependencyReleaseIds = depPlan.OrderedReleaseIds,
                ReasonCode = "queued_for_deployment",
                Message = "Reconfirmed eligibility and queued typed P5 deployment target.",
                UpdatedAtUtc = nowUtc
            },
            cancellationToken);

        await RecordHistoryAndAuditAsync(
            centreRepository,
            auditRepository,
            context,
            queued!,
            "SoftwareCentreRequestExecuted",
            actor.UserSid,
            nowUtc,
            cancellationToken);

        return Results.Ok(ToRequestDto(queued!));
    }

    private static async Task<IResult> CreateRollbackRequest(
        CreateSoftwareRollbackRequest? request,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        ISoftwareCentreRepository centreRepository,
        IDeploymentRepository deploymentRepository,
        DeploymentControlState deploymentControlState,
        IOptions<SoftwareCentreOptions> centreOptionsAccessor,
        IAuditRepository auditRepository,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is null ||
            request.DeviceId == Guid.Empty ||
            request.ProductId == Guid.Empty ||
            request.FromReleaseId == Guid.Empty ||
            request.TargetRollbackReleaseId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.Reason))
        {
            return HiveApiEndpoints.ValidationProblem("DeviceId, ProductId, FromReleaseId, TargetRollbackReleaseId, MigrationNotes, and Reason are required.");
        }

        var device = await deviceRepository.GetByIdAsync(request.DeviceId, cancellationToken);
        if (device is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Workstation not found", $"Workstation '{request.DeviceId}' was not found.");
        }

        var actor = context.User.ToActorIdentity();
        if (!ScopeAuthorizationService.CanAuthorizeSoftwareRollback(actor, device.SiteId))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to authorize software rollback for this site.");
        }

        var product = await softwareRepository.GetProductByIdAsync(request.ProductId, cancellationToken);
        var fromRelease = await softwareRepository.GetReleaseByIdAsync(request.FromReleaseId, cancellationToken);
        var targetRelease = await softwareRepository.GetReleaseByIdAsync(request.TargetRollbackReleaseId, cancellationToken);
        if (product is null || fromRelease is null || targetRelease is null)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status404NotFound, "Release not found", "Product or release not found.");
        }

        var targetMeta = await centreRepository.GetReleaseMetadataAsync(targetRelease.ReleaseId, cancellationToken);
        var signedTarget = await deploymentRepository.GetSignedManifestAsync(targetRelease.ReleaseId, cancellationToken);
        var decision = SoftwareRollbackEvaluator.Evaluate(
            product,
            fromRelease,
            targetRelease,
            targetMeta,
            isTargetSigned: signedTarget is not null,
            request.MigrationNotes);

        if (!decision.IsEligibleForSelfService)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Rollback validation failed",
                $"{decision.ReasonCode}: {decision.Message}");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var sanitizedMigration = ReleaseNotesSanitizer.Sanitize(request.MigrationNotes).SanitizedText;
        var idempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : BoundString(request.IdempotencyKey, 128);

        if (!centreOptionsAccessor.Value.EnableSelfServiceExecution)
        {
            var approvedRecord = new SoftwareCentreRequestRecord(
                Guid.NewGuid(),
                device.SiteId,
                device.DeviceId,
                product.ProductId,
                targetRelease.ReleaseId,
                SoftwareRequestKind.Rollback,
                SoftwareRequestState.Approved,
                actor.UserSid,
                idempotencyKey,
                MaintenanceWindowId: null,
                DeferredUntilUtc: null,
                LinkedDeploymentJobId: null,
                LinkedDeploymentTargetId: null,
                LinkedSupportTicketId: null,
                RollbackFromReleaseId: fromRelease.ReleaseId,
                MigrationNotes: sanitizedMigration,
                DependencyReleaseIds: new[] { targetRelease.ReleaseId },
                ReasonCode: "rollback_approved_awaiting_execution_flag",
                Message: decision.Message,
                ApprovedBySid: actor.UserSid,
                ApprovedAtUtc: nowUtc,
                nowUtc,
                nowUtc);

            var (created, _) = await centreRepository.CreateRequestAsync(approvedRecord, cancellationToken);
            await RecordHistoryAndAuditAsync(
                centreRepository,
                auditRepository,
                context,
                created,
                "SoftwareCentreRollbackAuthorized",
                actor.UserSid,
                nowUtc,
                cancellationToken);

            return Results.Created(
                $"{ProtocolConstants.ApiPrefix}/software-centre/requests/{created.RequestId:D}",
                ToRequestDto(created));
        }

        return await DispatchImmediateOrDeferredAsync(
            context,
            device,
            product,
            targetRelease,
            SoftwareRequestKind.Rollback,
            idempotencyKey,
            maintenanceWindowId: null,
            rollbackFromReleaseId: fromRelease.ReleaseId,
            migrationNotes: sanitizedMigration,
            new[] { targetRelease.ReleaseId },
            actor.UserSid,
            approvedBySid: actor.UserSid,
            approvedAtUtc: nowUtc,
            activeRing: null,
            centreRepository,
            deploymentRepository,
            deploymentControlState,
            auditRepository,
            nowUtc,
            cancellationToken);
    }

    private static async Task<IResult> ListHistory(
        Guid? deviceId,
        Guid? productId,
        HttpContext context,
        IDeviceRepository deviceRepository,
        ISoftwareCentreRepository centreRepository,
        CancellationToken cancellationToken)
    {
        var actor = context.User.ToActorIdentity();
        if (actor.IsDevice || actor.Roles.Count == 0)
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view Software Centre history.");
        }

        var visibleDevices = await deviceRepository.ListAsync(
            allowedSiteIds: actor.AllowedSiteIds,
            allSites: actor.AllSitesAccess,
            assignedUserSid: ScopeAuthorizationService.CanViewAllWorkstations(actor) ? null : actor.UserSid,
            cancellationToken: cancellationToken);

        var scopedDeviceIds = visibleDevices.Select(d => d.DeviceId).ToHashSet();
        if (deviceId.HasValue && !scopedDeviceIds.Contains(deviceId.Value))
        {
            return HiveApiEndpoints.ForbiddenProblem("Caller is not authorized to view Software Centre history for this workstation.");
        }

        var entries = await centreRepository.ListHistoryAsync(deviceId, productId, scopedDeviceIds, cancellationToken);
        return Results.Ok(entries.Select(ToHistoryDto).ToArray());
    }

    private static async Task<RolloutRingDecision> CheckRingAdmissionAsync(
        ISoftwareCentreRepository centreRepository,
        string siteId,
        Guid productId,
        Guid releaseId,
        ActorIdentity actor,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var rings = await centreRepository.ListRolloutRingsAsync(
            siteId,
            releaseId,
            actor.AllowedSiteIds,
            actor.AllSitesAccess,
            cancellationToken);

        var activeRing = rings
            .Where(r => r.ProductId == productId && string.Equals(r.SiteId, siteId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Stage)
            .FirstOrDefault();

        if (activeRing is null)
        {
            return new RolloutRingDecision(true, "no_ring_configured", "No staged ring restriction configured.");
        }

        var admission = SoftwareRolloutRingEvaluator.CanAdmitInstall(activeRing);
        if (!admission.Allowed)
        {
            return admission;
        }

        var incremented = activeRing with { ActiveCount = activeRing.ActiveCount + 1, UpdatedAtUtc = nowUtc };
        var saved = await centreRepository.UpsertRolloutRingAsync(incremented, cancellationToken);
        return admission with { UpdatedRing = saved };
    }

    private static async Task<IResult> DispatchImmediateOrDeferredAsync(
        HttpContext context,
        Device device,
        SoftwareProduct product,
        SoftwareRelease release,
        SoftwareRequestKind kind,
        string? idempotencyKey,
        Guid? maintenanceWindowId,
        Guid? rollbackFromReleaseId,
        string? migrationNotes,
        IReadOnlyList<Guid> dependencyOrder,
        string requestedBySid,
        string? approvedBySid,
        DateTimeOffset? approvedAtUtc,
        SoftwareRolloutRing? activeRing,
        ISoftwareCentreRepository centreRepository,
        IDeploymentRepository deploymentRepository,
        DeploymentControlState deploymentControlState,
        IAuditRepository auditRepository,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (deploymentControlState.DeploymentsPaused)
        {
            return HiveApiEndpoints.Problem(
                StatusCodes.Status409Conflict,
                "Deployments emergency stopped",
                $"deployments_emergency_stopped: {deploymentControlState.PauseReason}");
        }

        if (device.EnrollmentState != EnrollmentState.Active)
        {
            return HiveApiEndpoints.Problem(StatusCodes.Status409Conflict, "Device not active", "device_not_active: Target workstation is not Active.");
        }

        var state = SoftwareRequestState.Deferred;
        string reasonCode = "protected_workload_active";
        string message = "Protected Forensic Work Mode is active; request deferred fail-closed.";
        Guid? jobId = null;
        Guid? targetId = null;

        if (!device.ProtectedModeActive)
        {
            (jobId, targetId) = await DispatchTypedDeploymentAsync(
                deploymentRepository,
                device,
                product,
                release,
                requestedBySid,
                nowUtc,
                cancellationToken);
            state = SoftwareRequestState.QueuedForDeployment;
            reasonCode = kind == SoftwareRequestKind.Rollback ? "rollback_queued_for_deployment" : "queued_for_deployment";
            message = kind == SoftwareRequestKind.Rollback
                ? $"Validated rollback to {release.VersionRaw} queued via typed P5 deployment target."
                : $"Self-service install of {product.Name} {release.VersionRaw} queued via typed P5 deployment target.";
        }

        var req = new SoftwareCentreRequestRecord(
            Guid.NewGuid(),
            device.SiteId,
            device.DeviceId,
            product.ProductId,
            release.ReleaseId,
            kind,
            state,
            requestedBySid,
            idempotencyKey,
            maintenanceWindowId,
            DeferredUntilUtc: device.ProtectedModeActive ? nowUtc.AddMinutes(30) : null,
            jobId,
            targetId,
            LinkedSupportTicketId: null,
            rollbackFromReleaseId,
            migrationNotes,
            dependencyOrder,
            reasonCode,
            message,
            approvedBySid,
            approvedAtUtc,
            nowUtc,
            nowUtc);

        var (created, _) = await centreRepository.CreateRequestAsync(req, cancellationToken);
        await RecordHistoryAndAuditAsync(
            centreRepository,
            auditRepository,
            context,
            created,
            kind == SoftwareRequestKind.Rollback ? "SoftwareCentreRollbackQueued" : "SoftwareCentreInstallRequested",
            requestedBySid,
            nowUtc,
            cancellationToken);

        return Results.Created(
            $"{ProtocolConstants.ApiPrefix}/software-centre/requests/{created.RequestId:D}",
            ToRequestDto(created));
    }

    private static async Task<(Guid JobId, Guid TargetId)> DispatchTypedDeploymentAsync(
        IDeploymentRepository deploymentRepository,
        Device device,
        SoftwareProduct product,
        SoftwareRelease release,
        string createdBySid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var jobId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var job = new DeploymentJob(
            jobId,
            device.SiteId,
            release.ReleaseId,
            product.Name,
            release.VersionRaw,
            DeploymentPolicy.Optional,
            createdBySid,
            nowUtc);

        var target = new DeploymentTarget(
            targetId,
            jobId,
            device.DeviceId,
            DeploymentState.Pending,
            AttemptCount: 0,
            ActiveLeaseId: null,
            LeaseExpiresUtc: null,
            LastReasonCode: "software_centre_requested",
            LastMessage: "Queued from Software Centre.",
            DeferredUntilUtc: null,
            nowUtc);

        await deploymentRepository.CreateJobAsync(job, new[] { target }, cancellationToken);
        return (jobId, targetId);
    }

    private static async Task RecordHistoryAndAuditAsync(
        ISoftwareCentreRepository centreRepository,
        IAuditRepository auditRepository,
        HttpContext context,
        SoftwareCentreRequestRecord req,
        string action,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await centreRepository.AppendHistoryAsync(
            new SoftwareCentreHistoryRecord(
                Guid.NewGuid(),
                req.RequestId,
                req.DeviceId,
                req.ProductId,
                req.ReleaseId,
                action,
                req.State.ToString(),
                actorSid,
                req.ReasonCode,
                req.Message,
                nowUtc),
            cancellationToken);

        await AppendAuditAsync(
            auditRepository,
            context,
            actorSid,
            action,
            "SoftwareCentreRequest",
            req.RequestId.ToString("D"),
            req.State.ToString(),
            nowUtc,
            new
            {
                req.SiteId,
                req.DeviceId,
                req.ProductId,
                req.ReleaseId,
                Kind = req.Kind.ToString(),
                req.ReasonCode
            },
            cancellationToken);
    }

    private static Task AppendAuditAsync(
        IAuditRepository auditRepository,
        HttpContext context,
        string actorSid,
        string action,
        string targetType,
        string targetId,
        string outcome,
        DateTimeOffset nowUtc,
        object metadata,
        CancellationToken cancellationToken) =>
        auditRepository.AppendAsync(
            AuditEvent.Create(
                "User",
                actorSid,
                action,
                targetType,
                targetId,
                outcome,
                null,
                CorrelationIdMiddleware.GetCorrelationId(context),
                nowUtc,
                JsonSerializer.Serialize(metadata)),
            cancellationToken);

    private static MaintenanceWindowDto ToWindowDto(MaintenanceWindow w) =>
        new(w.WindowId, w.SiteId, w.Name, w.StartsAtUtc, w.EndsAtUtc, w.IsActive, w.CreatedBySid, w.CreatedAtUtc);

    private static SoftwareRolloutRingDto ToRingDto(SoftwareRolloutRing r) =>
        new(
            r.RingId,
            r.SiteId,
            r.ProductId,
            r.ReleaseId,
            r.Stage.ToString(),
            r.Status.ToString(),
            r.MaxConcurrentInstalls,
            r.MaxBandwidthKbps,
            r.MaxFailurePercent,
            r.ActiveCount,
            r.SucceededCount,
            r.FailedCount,
            r.PauseReason,
            r.UpdatedAtUtc);

    private static SoftwareCentreRequestDto ToRequestDto(SoftwareCentreRequestRecord r) =>
        new(
            r.RequestId,
            r.SiteId,
            r.DeviceId,
            r.ProductId,
            r.ReleaseId,
            r.Kind.ToString(),
            r.State.ToString(),
            r.RequestedBySid,
            r.IdempotencyKey,
            r.MaintenanceWindowId,
            r.DeferredUntilUtc,
            r.LinkedDeploymentJobId,
            r.LinkedDeploymentTargetId,
            r.LinkedSupportTicketId,
            r.RollbackFromReleaseId,
            r.MigrationNotes,
            r.DependencyReleaseIds,
            r.ReasonCode,
            r.Message,
            r.ApprovedBySid,
            r.ApprovedAtUtc,
            r.CreatedAtUtc,
            r.UpdatedAtUtc);

    private static SoftwareCentreHistoryEntryDto ToHistoryDto(SoftwareCentreHistoryRecord h) =>
        new(
            h.EntryId,
            h.RequestId,
            h.DeviceId,
            h.ProductId,
            h.ReleaseId,
            h.Action,
            h.State,
            h.ActorSid,
            h.ReasonCode,
            h.Message,
            h.OccurredAtUtc);

    private static SoftwareRelease? ResolveActiveApprovedRelease(
        SoftwareProduct product,
        IEnumerable<SoftwareRelease> releases)
    {
        SoftwareRelease? best = null;
        foreach (var candidate in releases)
        {
            if (candidate.ApprovalState != ReleaseApprovalState.Approved)
            {
                continue;
            }

            if (best is null)
            {
                best = candidate;
                continue;
            }

            var candidateTs = candidate.ApprovedAtUtc ?? candidate.CreatedAtUtc;
            var bestTs = best.ApprovedAtUtc ?? best.CreatedAtUtc;
            if (candidateTs > bestTs)
            {
                best = candidate;
            }
            else if (candidateTs == bestTs &&
                     SoftwareVersionComparer.Compare(candidate.VersionRaw, best.VersionRaw, product.VersionScheme) == VersionComparisonOutcome.Newer)
            {
                best = candidate;
            }
        }

        return best;
    }

    private static string BoundString(string value, int maxLength)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
