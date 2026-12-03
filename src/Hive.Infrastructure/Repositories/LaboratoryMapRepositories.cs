using System.Text;
using Hive.Contracts;
using Hive.Domain.Devices;
using Hive.Domain.Fleet;
using Hive.Domain.Laboratory;
using Hive.Domain.Software;
using Npgsql;

namespace Hive.Infrastructure.Repositories;

internal sealed record StoredFloorPlan(
    Guid FloorPlanId,
    string SiteId,
    Guid LocationId,
    string Title,
    int CanvasWidth,
    int CanvasHeight,
    int GridSize,
    string UnitsLabel,
    int CurrentRevisionNumber,
    byte[]? BackgroundBytes,
    string? BackgroundContentType,
    int? BackgroundWidthPx,
    int? BackgroundHeightPx,
    string? BackgroundSha256,
    long RowVersion,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

internal sealed record StoredFloorPlanRevision(
    Guid RevisionId,
    Guid FloorPlanId,
    int RevisionNumber,
    string? ChangeSummary,
    string CreatedByUserSid,
    DateTimeOffset CreatedAtUtc);

internal sealed record StoredAssetPlacement(
    Guid PlacementId,
    Guid FloorPlanId,
    int RevisionNumber,
    Guid AssetId,
    Guid? LinkedDeviceId,
    string? PlacementLabel,
    double NormalizedX,
    double NormalizedY,
    double RotationDegrees,
    bool IsAlias,
    bool IsActive,
    DateTimeOffset CreatedAtUtc);

public enum LabMutationStatus
{
    Success,
    NotFound,
    RevisionNotFound,
    DuplicateCode,
    DuplicatePrimaryPlacement,
    ConcurrencyConflict,
    ValidationFailed
}

public sealed record LocationMutationResult(
    LabMutationStatus Status,
    LocationDto? Location,
    string? ErrorDetail = null);

public sealed record FloorPlanSummaryResult(
    LabMutationStatus Status,
    FloorPlanSummaryDto? Summary,
    string? ErrorDetail = null);

public sealed record FloorPlanDetailResult(
    LabMutationStatus Status,
    FloorPlanDetailDto? Detail,
    string? ErrorDetail = null);

public sealed record FloorPlanBackgroundData(
    Guid FloorPlanId,
    string SiteId,
    byte[] Bytes,
    string ContentType,
    string Sha256Hex);

public interface ILaboratoryMapRepository
{
    Task<LocationMutationResult> CreateLocationAsync(
        CreateLocationRequest request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocationDto>> ListLocationsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<LocationDto?> GetLocationAsync(
        Guid locationId,
        CancellationToken cancellationToken = default);

    Task<FloorPlanSummaryResult> CreateFloorPlanAsync(
        CreateFloorPlanRequest request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FloorPlanSummaryDto>> ListFloorPlansAsync(
        string? siteId = null,
        Guid? locationId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default);

    Task<FloorPlanSummaryDto?> GetFloorPlanSummaryAsync(
        Guid floorPlanId,
        CancellationToken cancellationToken = default);

    Task<FloorPlanDetailDto?> GetFloorPlanDetailAsync(
        Guid floorPlanId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<FloorPlanDetailResult> SaveLayoutAsync(
        Guid floorPlanId,
        SaveFloorPlanLayoutRequest request,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<FloorPlanDetailResult> RevertRevisionAsync(
        Guid floorPlanId,
        RevertFloorPlanRevisionRequest request,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<FloorPlanSummaryDto?> SetBackgroundAsync(
        Guid floorPlanId,
        byte[] imageBytes,
        string contentType,
        int widthPx,
        int heightPx,
        string sha256Hex,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default);

    Task<FloorPlanBackgroundData?> GetBackgroundAsync(
        Guid floorPlanId,
        CancellationToken cancellationToken = default);
}

internal static class LaboratoryMapOverlayEnricher
{
    private sealed record DeviceLiveSnapshot(
        string ConnectivityState,
        string ProtectionState,
        string HealthSeverity,
        string ComplianceStatus,
        bool IsStale,
        DateTimeOffset? LastSeenAtUtc);

    public static async Task<FloorPlanDetailDto> BuildDetailAsync(
        FloorPlanSummaryDto summary,
        IReadOnlyList<StoredAssetPlacement> activePlacements,
        IReadOnlyList<FloorPlanRevisionSummaryDto> revisions,
        IReadOnlySet<Guid> activelyPlacedPrimaryAssetIds,
        IDeviceRepository deviceRepository,
        IAssetRepository assetRepository,
        ISoftwareRepository softwareRepository,
        IFleetIntelligenceRepository fleetRepository,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var siteAssets = await assetRepository.ListAssetsAsync(
            siteId: summary.SiteId,
            allSites: true,
            cancellationToken: cancellationToken);
        var assetsById = siteAssets.ToDictionary(a => a.AssetId);

        var unplacedAssets = siteAssets
            .Where(a => !activelyPlacedPrimaryAssetIds.Contains(a.AssetId))
            .OrderBy(a => a.AssetNumber, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var effectiveDeviceIds = new HashSet<Guid>();
        foreach (var placement in activePlacements)
        {
            assetsById.TryGetValue(placement.AssetId, out var asset);
            var effectiveDeviceId = placement.LinkedDeviceId ?? asset?.LinkedDeviceId;
            if (effectiveDeviceId.HasValue)
            {
                effectiveDeviceIds.Add(effectiveDeviceId.Value);
            }
        }

        var deviceSnapshots = await LoadDeviceLiveSnapshotsAsync(
            summary.SiteId,
            effectiveDeviceIds,
            deviceRepository,
            softwareRepository,
            fleetRepository,
            nowUtc,
            cancellationToken);

        var overlayPlacements = new List<AssetPlacementOverlayDto>(activePlacements.Count);
        foreach (var placement in activePlacements)
        {
            if (!assetsById.TryGetValue(placement.AssetId, out var asset))
            {
                var detail = await assetRepository.GetAssetDetailAsync(placement.AssetId, cancellationToken);
                if (detail is not null)
                {
                    asset = AssetRepositoryHelpers.ToSummary(detail);
                }
            }

            var effectiveDeviceId = placement.LinkedDeviceId ?? asset?.LinkedDeviceId;
            var snapshot = effectiveDeviceId.HasValue && deviceSnapshots.TryGetValue(effectiveDeviceId.Value, out var found)
                ? found
                : null;

            overlayPlacements.Add(new AssetPlacementOverlayDto(
                placement.PlacementId,
                placement.FloorPlanId,
                placement.RevisionNumber,
                placement.AssetId,
                asset?.AssetNumber ?? placement.AssetId.ToString("D"),
                asset?.Category ?? "Unknown",
                asset?.Status ?? "Unknown",
                asset?.Condition ?? "Unknown",
                asset?.AllocatedUserSid,
                effectiveDeviceId,
                placement.PlacementLabel,
                placement.NormalizedX,
                placement.NormalizedY,
                placement.RotationDegrees,
                placement.IsAlias,
                snapshot?.ConnectivityState ?? "Unknown",
                snapshot?.ProtectionState ?? "Unknown",
                snapshot?.HealthSeverity ?? "Unknown",
                snapshot?.ComplianceStatus ?? "Unknown",
                snapshot?.IsStale ?? false,
                snapshot?.LastSeenAtUtc));
        }

        var orderedRevisions = revisions
            .OrderByDescending(r => r.RevisionNumber)
            .ToArray();

        return new FloorPlanDetailDto(
            summary,
            overlayPlacements,
            unplacedAssets,
            orderedRevisions);
    }

    private static async Task<Dictionary<Guid, DeviceLiveSnapshot>> LoadDeviceLiveSnapshotsAsync(
        string siteId,
        IReadOnlySet<Guid> deviceIds,
        IDeviceRepository deviceRepository,
        ISoftwareRepository softwareRepository,
        IFleetIntelligenceRepository fleetRepository,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, DeviceLiveSnapshot>();
        if (deviceIds.Count == 0)
        {
            return result;
        }

        var siteDevices = await deviceRepository.ListAsync(
            siteId: siteId,
            allSites: true,
            cancellationToken: cancellationToken);
        var devicesById = siteDevices.ToDictionary(d => d.DeviceId);

        var matchedDeviceIds = deviceIds.Where(devicesById.ContainsKey).ToArray();
        if (matchedDeviceIds.Length == 0)
        {
            return result;
        }

        var products = await softwareRepository.ListProductsAsync(cancellationToken);
        IReadOnlyDictionary<Guid, SoftwareRelease> approvedReleases = new Dictionary<Guid, SoftwareRelease>();
        IReadOnlyList<SoftwareExemption> exemptions = Array.Empty<SoftwareExemption>();
        Dictionary<Guid, DeviceInventoryRecord> inventoriesByDevice = new();

        if (products.Count > 0)
        {
            var releases = await softwareRepository.ListReleasesAsync(cancellationToken: cancellationToken);
            approvedReleases = releases
                .Where(r => r.ApprovalState == ReleaseApprovalState.Approved)
                .GroupBy(r => r.ProductId)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(r => r.ApprovedAtUtc ?? r.CreatedAtUtc)
                        .ThenByDescending(r => r.CreatedAtUtc)
                        .First());
            exemptions = await softwareRepository.ListExemptionsAsync(cancellationToken: cancellationToken);
            var inventories = await softwareRepository.ListDeviceInventoriesAsync(matchedDeviceIds, cancellationToken);
            inventoriesByDevice = inventories.ToDictionary(i => i.DeviceId);
        }

        var healthRules = await fleetRepository.ListHealthRulesAsync(cancellationToken);
        var osPolicies = await fleetRepository.ListOsPoliciesAsync(siteId, cancellationToken);
        var activeOsPolicies = osPolicies.Where(p => p.State == OsPolicyState.Active).ToArray();

        foreach (var deviceId in matchedDeviceIds)
        {
            var device = devicesById[deviceId];
            var connectivity = DeviceConnectivityEvaluator.Evaluate(device.LastSeenUtc, nowUtc);
            var isStale = connectivity != ConnectivityState.Online;

            var protectionState = device.ProtectedModeActive
                ? "Protected"
                : connectivity == ConnectivityState.Online
                    ? "Normal"
                    : "Unknown";

            var healthState = await fleetRepository.GetHealthStateAsync(deviceId, 200, nowUtc, cancellationToken);
            var healthSummary = EventHealthSanitizer.EvaluateHealthSummary(
                healthState.Events,
                healthRules,
                healthState.HasRecentLogGap,
                nowUtc);

            var complianceStatus = await EvaluateComplianceStatusAsync(
                device,
                products,
                approvedReleases,
                exemptions,
                inventoriesByDevice.TryGetValue(deviceId, out var inventory) ? inventory : null,
                activeOsPolicies,
                fleetRepository,
                nowUtc,
                cancellationToken);

            result[deviceId] = new DeviceLiveSnapshot(
                connectivity.ToString(),
                protectionState,
                healthSummary.OverallHealthStatus,
                complianceStatus,
                isStale,
                device.LastSeenUtc);
        }

        return result;
    }

    private static async Task<string> EvaluateComplianceStatusAsync(
        Device device,
        IReadOnlyList<SoftwareProduct> products,
        IReadOnlyDictionary<Guid, SoftwareRelease> approvedReleases,
        IReadOnlyList<SoftwareExemption> exemptions,
        DeviceInventoryRecord? inventory,
        IReadOnlyList<OsPolicy> activeOsPolicies,
        IFleetIntelligenceRepository fleetRepository,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (products.Count > 0)
        {
            var items = inventory?.Items ?? Array.Empty<DeviceSoftwareInstallation>();
            var inventoryIsComplete = inventory?.IsComplete ?? false;

            var hasUpdateRequired = false;
            var hasAheadUnapproved = false;
            var hasNotInstalled = false;
            var hasUnknown = false;
            var hasExempt = false;

            foreach (var product in products)
            {
                var matching = items.Where(i => SoftwareComplianceEvaluator.MatchesProduct(i, product)).ToArray();
                approvedReleases.TryGetValue(product.ProductId, out var approvedRelease);
                var eval = SoftwareComplianceEvaluator.Evaluate(
                    device.DeviceId,
                    product,
                    approvedRelease,
                    matching,
                    inventoryIsComplete,
                    exemptions,
                    nowUtc);

                switch (eval.Status)
                {
                    case ComplianceStatus.UpdateRequired:
                        hasUpdateRequired = true;
                        break;
                    case ComplianceStatus.AheadUnapproved:
                        hasAheadUnapproved = true;
                        break;
                    case ComplianceStatus.NotInstalled:
                        hasNotInstalled = true;
                        break;
                    case ComplianceStatus.Unknown:
                        hasUnknown = true;
                        break;
                    case ComplianceStatus.Exempt:
                        hasExempt = true;
                        break;
                }
            }

            if (hasUpdateRequired) return nameof(ComplianceStatus.UpdateRequired);
            if (hasAheadUnapproved) return nameof(ComplianceStatus.AheadUnapproved);
            if (hasNotInstalled) return nameof(ComplianceStatus.NotInstalled);
            if (hasUnknown) return nameof(ComplianceStatus.Unknown);
            if (hasExempt) return nameof(ComplianceStatus.Exempt);
            return nameof(ComplianceStatus.Compliant);
        }

        if (activeOsPolicies.Count > 0 || WindowsBaseline.Current is not null)
        {
            var osObs = await fleetRepository.GetOsObservationAsync(device.DeviceId, cancellationToken);
            if (osObs is null)
            {
                return nameof(ComplianceStatus.Unknown);
            }

            var osExceptions = await fleetRepository.ListExceptionsForDeviceAsync(device.DeviceId, cancellationToken);
            var eval = WindowsOsPolicyEvaluator.Evaluate(device.SiteId, osObs.Observation, activeOsPolicies, osExceptions, nowUtc, WindowsBaseline.Current);
            return eval.Status.ToString();
        }

        return nameof(ComplianceStatus.Unknown);
    }
}

public sealed class InMemoryLaboratoryMapRepository : ILaboratoryMapRepository
{
    private readonly InMemoryHiveStore _store;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IAssetRepository _assetRepository;
    private readonly ISoftwareRepository _softwareRepository;
    private readonly IFleetIntelligenceRepository _fleetRepository;

    public InMemoryLaboratoryMapRepository(
        InMemoryHiveStore store,
        IDeviceRepository deviceRepository,
        IAssetRepository assetRepository,
        ISoftwareRepository softwareRepository,
        IFleetIntelligenceRepository fleetRepository)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _assetRepository = assetRepository ?? throw new ArgumentNullException(nameof(assetRepository));
        _softwareRepository = softwareRepository ?? throw new ArgumentNullException(nameof(softwareRepository));
        _fleetRepository = fleetRepository ?? throw new ArgumentNullException(nameof(fleetRepository));
    }

    public Task<LocationMutationResult> CreateLocationAsync(
        CreateLocationRequest request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var siteId = request.SiteId.Trim();
        var name = request.Name.Trim();
        var code = request.Code.Trim();
        var description = RepositoryNormalization.NormalizeOptional(request.Description);

        if (!LocationHierarchyValidator.TryParseKind(request.Kind, out var childKind))
        {
            return Task.FromResult(new LocationMutationResult(
                LabMutationStatus.ValidationFailed,
                null,
                $"Unsupported location kind '{request.Kind}'."));
        }

        lock (_store.SyncRoot)
        {
            LocationKind? parentKind = null;
            if (request.ParentLocationId.HasValue)
            {
                if (!_store.LabLocations.TryGetValue(request.ParentLocationId.Value, out var parent))
                {
                    return Task.FromResult(new LocationMutationResult(
                        LabMutationStatus.ValidationFailed,
                        null,
                        $"Parent location '{request.ParentLocationId.Value:D}' was not found."));
                }

                if (!string.Equals(parent.SiteId, siteId, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new LocationMutationResult(
                        LabMutationStatus.ValidationFailed,
                        null,
                        $"Parent location belongs to site '{parent.SiteId}', which does not match '{siteId}'."));
                }

                if (!LocationHierarchyValidator.TryParseKind(parent.Kind, out var parsedParentKind))
                {
                    return Task.FromResult(new LocationMutationResult(
                        LabMutationStatus.ValidationFailed,
                        null,
                        $"Parent location has invalid kind '{parent.Kind}'."));
                }

                parentKind = parsedParentKind;
            }

            if (!LocationHierarchyValidator.IsValidParent(childKind, parentKind, out var hierarchyError))
            {
                return Task.FromResult(new LocationMutationResult(
                    LabMutationStatus.ValidationFailed,
                    null,
                    hierarchyError));
            }

            if (_store.LabLocations.Values.Any(l =>
                    string.Equals(l.SiteId, siteId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(new LocationMutationResult(
                    LabMutationStatus.DuplicateCode,
                    null,
                    $"Location code '{code}' already exists in site '{siteId}'."));
            }

            var location = new LocationDto(
                Guid.NewGuid(),
                siteId,
                childKind.ToString(),
                request.ParentLocationId,
                name,
                code,
                description,
                nowUtc,
                nowUtc);

            _store.LabLocations[location.LocationId] = location;
            return Task.FromResult(new LocationMutationResult(LabMutationStatus.Success, location));
        }
    }

    public Task<IReadOnlyList<LocationDto>> ListLocationsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IEnumerable<LocationDto> query = _store.LabLocations.Values;

            if (!string.IsNullOrWhiteSpace(siteId))
            {
                var trimmed = siteId.Trim();
                query = query.Where(l => string.Equals(l.SiteId, trimmed, StringComparison.OrdinalIgnoreCase));
            }

            if (!allSites && allowedSiteIds is not null)
            {
                query = query.Where(l => allowedSiteIds.Contains(l.SiteId));
            }

            IReadOnlyList<LocationDto> result = query
                .OrderBy(l => l.SiteId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(l => l.Kind, StringComparer.OrdinalIgnoreCase)
                .ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return Task.FromResult(result);
        }
    }

    public Task<LocationDto?> GetLocationAsync(
        Guid locationId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            _store.LabLocations.TryGetValue(locationId, out var location);
            return Task.FromResult(location);
        }
    }

    public Task<FloorPlanSummaryResult> CreateFloorPlanAsync(
        CreateFloorPlanRequest request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var siteId = request.SiteId.Trim();
        var title = request.Title.Trim();
        var unitsLabel = string.IsNullOrWhiteSpace(request.UnitsLabel) ? "px" : request.UnitsLabel.Trim();

        lock (_store.SyncRoot)
        {
            if (!_store.LabLocations.TryGetValue(request.LocationId, out var location))
            {
                return Task.FromResult(new FloorPlanSummaryResult(
                    LabMutationStatus.NotFound,
                    null,
                    $"Location '{request.LocationId:D}' was not found."));
            }

            if (!string.Equals(location.SiteId, siteId, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new FloorPlanSummaryResult(
                    LabMutationStatus.ValidationFailed,
                    null,
                    $"Location '{request.LocationId:D}' belongs to site '{location.SiteId}', not '{siteId}'."));
            }

            var plan = new StoredFloorPlan(
                Guid.NewGuid(),
                siteId,
                location.LocationId,
                title,
                request.CanvasWidth,
                request.CanvasHeight,
                request.GridSize,
                unitsLabel,
                CurrentRevisionNumber: 0,
                BackgroundBytes: null,
                BackgroundContentType: null,
                BackgroundWidthPx: null,
                BackgroundHeightPx: null,
                BackgroundSha256: null,
                RowVersion: 1,
                CreatedAtUtc: nowUtc,
                UpdatedAtUtc: nowUtc);

            _store.FloorPlans[plan.FloorPlanId] = plan;
            _store.FloorPlanRevisions[plan.FloorPlanId] = new List<StoredFloorPlanRevision>();
            _store.AssetPlacements[plan.FloorPlanId] = new List<StoredAssetPlacement>();

            return Task.FromResult(new FloorPlanSummaryResult(
                LabMutationStatus.Success,
                ToSummaryLocked(plan, location.Name)));
        }
    }

    public Task<IReadOnlyList<FloorPlanSummaryDto>> ListFloorPlansAsync(
        string? siteId = null,
        Guid? locationId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            IEnumerable<StoredFloorPlan> query = _store.FloorPlans.Values;

            if (!string.IsNullOrWhiteSpace(siteId))
            {
                var trimmed = siteId.Trim();
                query = query.Where(fp => string.Equals(fp.SiteId, trimmed, StringComparison.OrdinalIgnoreCase));
            }

            if (locationId.HasValue)
            {
                query = query.Where(fp => fp.LocationId == locationId.Value);
            }

            if (!allSites && allowedSiteIds is not null)
            {
                query = query.Where(fp => allowedSiteIds.Contains(fp.SiteId));
            }

            IReadOnlyList<FloorPlanSummaryDto> results = query
                .OrderBy(fp => fp.SiteId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(fp => fp.Title, StringComparer.OrdinalIgnoreCase)
                .Select(fp => ToSummaryLocked(fp, ResolveLocationNameLocked(fp.LocationId)))
                .ToArray();

            return Task.FromResult(results);
        }
    }

    public Task<FloorPlanSummaryDto?> GetFloorPlanSummaryAsync(
        Guid floorPlanId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.FloorPlans.TryGetValue(floorPlanId, out var plan))
            {
                return Task.FromResult<FloorPlanSummaryDto?>(null);
            }

            return Task.FromResult<FloorPlanSummaryDto?>(ToSummaryLocked(plan, ResolveLocationNameLocked(plan.LocationId)));
        }
    }

    public async Task<FloorPlanDetailDto?> GetFloorPlanDetailAsync(
        Guid floorPlanId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        FloorPlanSummaryDto summary;
        StoredAssetPlacement[] activePlacements;
        FloorPlanRevisionSummaryDto[] revisions;
        HashSet<Guid> activelyPlacedPrimaryAssetIds;

        lock (_store.SyncRoot)
        {
            if (!_store.FloorPlans.TryGetValue(floorPlanId, out var plan))
            {
                return null;
            }

            summary = ToSummaryLocked(plan, ResolveLocationNameLocked(plan.LocationId));

            var planPlacements = _store.AssetPlacements.TryGetValue(floorPlanId, out var placementList)
                ? placementList
                : new List<StoredAssetPlacement>();

            activePlacements = planPlacements
                .Where(p => p.IsActive)
                .OrderBy(p => p.CreatedAtUtc)
                .ThenBy(p => p.PlacementId)
                .ToArray();

            var planRevisions = _store.FloorPlanRevisions.TryGetValue(floorPlanId, out var revList)
                ? revList
                : new List<StoredFloorPlanRevision>();

            revisions = planRevisions
                .OrderByDescending(r => r.RevisionNumber)
                .Select(r => new FloorPlanRevisionSummaryDto(
                    r.RevisionId,
                    r.FloorPlanId,
                    r.RevisionNumber,
                    r.ChangeSummary,
                    r.CreatedByUserSid,
                    r.CreatedAtUtc,
                    planPlacements.Count(p => p.RevisionNumber == r.RevisionNumber)))
                .ToArray();

            activelyPlacedPrimaryAssetIds = _store.AssetPlacements.Values
                .SelectMany(list => list)
                .Where(p => p.IsActive && !p.IsAlias)
                .Select(p => p.AssetId)
                .ToHashSet();
        }

        return await LaboratoryMapOverlayEnricher.BuildDetailAsync(
            summary,
            activePlacements,
            revisions,
            activelyPlacedPrimaryAssetIds,
            _deviceRepository,
            _assetRepository,
            _softwareRepository,
            _fleetRepository,
            nowUtc,
            cancellationToken);
    }

    public async Task<FloorPlanDetailResult> SaveLayoutAsync(
        Guid floorPlanId,
        SaveFloorPlanLayoutRequest request,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!PlacementCoordinateValidator.TryValidateBatch(request.Placements, out var validationError))
        {
            return new FloorPlanDetailResult(LabMutationStatus.ValidationFailed, null, validationError);
        }

        lock (_store.SyncRoot)
        {
            if (!_store.FloorPlans.TryGetValue(floorPlanId, out var plan))
            {
                return new FloorPlanDetailResult(
                    LabMutationStatus.NotFound,
                    null,
                    $"Floor plan '{floorPlanId:D}' was not found.");
            }

            if (plan.RowVersion != request.ExpectedRowVersion)
            {
                return new FloorPlanDetailResult(
                    LabMutationStatus.ConcurrencyConflict,
                    null,
                    "Floor plan was modified by another request. Reload and retry with the current RowVersion.");
            }

            foreach (var input in request.Placements)
            {
                if (!_store.Assets.TryGetValue(input.AssetId, out var asset))
                {
                    return new FloorPlanDetailResult(
                        LabMutationStatus.ValidationFailed,
                        null,
                        $"Asset '{input.AssetId:D}' was not found.");
                }

                if (!string.Equals(asset.SiteId, plan.SiteId, StringComparison.OrdinalIgnoreCase))
                {
                    return new FloorPlanDetailResult(
                        LabMutationStatus.ValidationFailed,
                        null,
                        $"Asset '{asset.AssetNumber}' belongs to site '{asset.SiteId}', which does not match floor plan site '{plan.SiteId}'.");
                }

                if (!input.IsAlias)
                {
                    var conflictingPlacement = _store.AssetPlacements
                        .Where(kvp => kvp.Key != floorPlanId)
                        .SelectMany(kvp => kvp.Value)
                        .FirstOrDefault(p => p.AssetId == input.AssetId && p.IsActive && !p.IsAlias);

                    if (conflictingPlacement is not null)
                    {
                        return new FloorPlanDetailResult(
                            LabMutationStatus.DuplicatePrimaryPlacement,
                            null,
                            $"Asset '{asset.AssetNumber}' already has an active primary placement on floor plan '{conflictingPlacement.FloorPlanId:D}'. Set IsAlias=true or remove it from the other floor plan first.");
                    }
                }
            }

            var newRevisionNumber = plan.CurrentRevisionNumber + 1;
            var changeSummary = RepositoryNormalization.NormalizeOptional(request.ChangeSummary);

            if (!_store.AssetPlacements.TryGetValue(floorPlanId, out var planPlacements))
            {
                planPlacements = new List<StoredAssetPlacement>();
                _store.AssetPlacements[floorPlanId] = planPlacements;
            }

            for (var i = 0; i < planPlacements.Count; i++)
            {
                if (planPlacements[i].IsActive)
                {
                    planPlacements[i] = planPlacements[i] with { IsActive = false };
                }
            }

            foreach (var input in request.Placements)
            {
                var asset = _store.Assets[input.AssetId];
                planPlacements.Add(new StoredAssetPlacement(
                    Guid.NewGuid(),
                    floorPlanId,
                    newRevisionNumber,
                    input.AssetId,
                    input.LinkedDeviceId ?? asset.LinkedDeviceId,
                    RepositoryNormalization.NormalizeOptional(input.PlacementLabel),
                    input.NormalizedX,
                    input.NormalizedY,
                    input.RotationDegrees,
                    input.IsAlias,
                    IsActive: true,
                    CreatedAtUtc: nowUtc));
            }

            if (!_store.FloorPlanRevisions.TryGetValue(floorPlanId, out var revList))
            {
                revList = new List<StoredFloorPlanRevision>();
                _store.FloorPlanRevisions[floorPlanId] = revList;
            }

            revList.Add(new StoredFloorPlanRevision(
                Guid.NewGuid(),
                floorPlanId,
                newRevisionNumber,
                changeSummary,
                actorSid,
                nowUtc));

            _store.FloorPlans[floorPlanId] = plan with
            {
                CurrentRevisionNumber = newRevisionNumber,
                RowVersion = plan.RowVersion + 1,
                UpdatedAtUtc = nowUtc
            };
        }

        var detail = await GetFloorPlanDetailAsync(floorPlanId, nowUtc, cancellationToken);
        return new FloorPlanDetailResult(LabMutationStatus.Success, detail);
    }

    public async Task<FloorPlanDetailResult> RevertRevisionAsync(
        Guid floorPlanId,
        RevertFloorPlanRevisionRequest request,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_store.SyncRoot)
        {
            if (!_store.FloorPlans.TryGetValue(floorPlanId, out var plan))
            {
                return new FloorPlanDetailResult(
                    LabMutationStatus.NotFound,
                    null,
                    $"Floor plan '{floorPlanId:D}' was not found.");
            }

            if (plan.RowVersion != request.ExpectedRowVersion)
            {
                return new FloorPlanDetailResult(
                    LabMutationStatus.ConcurrencyConflict,
                    null,
                    "Floor plan was modified by another request. Reload and retry with the current RowVersion.");
            }

            var revList = _store.FloorPlanRevisions.TryGetValue(floorPlanId, out var revs)
                ? revs
                : new List<StoredFloorPlanRevision>();

            if (!revList.Any(r => r.RevisionNumber == request.TargetRevisionNumber))
            {
                return new FloorPlanDetailResult(
                    LabMutationStatus.RevisionNotFound,
                    null,
                    $"Revision {request.TargetRevisionNumber} was not found for floor plan '{floorPlanId:D}'.");
            }

            if (!_store.AssetPlacements.TryGetValue(floorPlanId, out var planPlacements))
            {
                planPlacements = new List<StoredAssetPlacement>();
                _store.AssetPlacements[floorPlanId] = planPlacements;
            }

            var targetPlacements = planPlacements
                .Where(p => p.RevisionNumber == request.TargetRevisionNumber)
                .ToArray();

            foreach (var target in targetPlacements)
            {
                if (!target.IsAlias)
                {
                    var conflictingPlacement = _store.AssetPlacements
                        .Where(kvp => kvp.Key != floorPlanId)
                        .SelectMany(kvp => kvp.Value)
                        .FirstOrDefault(p => p.AssetId == target.AssetId && p.IsActive && !p.IsAlias);

                    if (conflictingPlacement is not null)
                    {
                        return new FloorPlanDetailResult(
                            LabMutationStatus.DuplicatePrimaryPlacement,
                            null,
                            $"Cannot revert: asset '{target.AssetId:D}' currently has an active primary placement on floor plan '{conflictingPlacement.FloorPlanId:D}'.");
                    }
                }
            }

            var newRevisionNumber = plan.CurrentRevisionNumber + 1;

            for (var i = 0; i < planPlacements.Count; i++)
            {
                if (planPlacements[i].IsActive)
                {
                    planPlacements[i] = planPlacements[i] with { IsActive = false };
                }
            }

            foreach (var target in targetPlacements)
            {
                planPlacements.Add(target with
                {
                    PlacementId = Guid.NewGuid(),
                    RevisionNumber = newRevisionNumber,
                    IsActive = true,
                    CreatedAtUtc = nowUtc
                });
            }

            var summaryText = string.IsNullOrWhiteSpace(request.Reason)
                ? $"Reverted to revision {request.TargetRevisionNumber}"
                : $"Reverted to revision {request.TargetRevisionNumber}: {request.Reason.Trim()}";

            revList.Add(new StoredFloorPlanRevision(
                Guid.NewGuid(),
                floorPlanId,
                newRevisionNumber,
                summaryText,
                actorSid,
                nowUtc));

            _store.FloorPlans[floorPlanId] = plan with
            {
                CurrentRevisionNumber = newRevisionNumber,
                RowVersion = plan.RowVersion + 1,
                UpdatedAtUtc = nowUtc
            };
        }

        var detail = await GetFloorPlanDetailAsync(floorPlanId, nowUtc, cancellationToken);
        return new FloorPlanDetailResult(LabMutationStatus.Success, detail);
    }

    public Task<FloorPlanSummaryDto?> SetBackgroundAsync(
        Guid floorPlanId,
        byte[] imageBytes,
        string contentType,
        int widthPx,
        int heightPx,
        string sha256Hex,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.FloorPlans.TryGetValue(floorPlanId, out var plan))
            {
                return Task.FromResult<FloorPlanSummaryDto?>(null);
            }

            var updated = plan with
            {
                BackgroundBytes = imageBytes.ToArray(),
                BackgroundContentType = contentType,
                BackgroundWidthPx = widthPx,
                BackgroundHeightPx = heightPx,
                BackgroundSha256 = sha256Hex,
                RowVersion = plan.RowVersion + 1,
                UpdatedAtUtc = nowUtc
            };

            _store.FloorPlans[floorPlanId] = updated;
            return Task.FromResult<FloorPlanSummaryDto?>(ToSummaryLocked(updated, ResolveLocationNameLocked(updated.LocationId)));
        }
    }

    public Task<FloorPlanBackgroundData?> GetBackgroundAsync(
        Guid floorPlanId,
        CancellationToken cancellationToken = default)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.FloorPlans.TryGetValue(floorPlanId, out var plan) ||
                plan.BackgroundBytes is null ||
                string.IsNullOrWhiteSpace(plan.BackgroundContentType))
            {
                return Task.FromResult<FloorPlanBackgroundData?>(null);
            }

            return Task.FromResult<FloorPlanBackgroundData?>(new FloorPlanBackgroundData(
                plan.FloorPlanId,
                plan.SiteId,
                plan.BackgroundBytes.ToArray(),
                plan.BackgroundContentType,
                plan.BackgroundSha256 ?? string.Empty));
        }
    }

    private string ResolveLocationNameLocked(Guid locationId) =>
        _store.LabLocations.TryGetValue(locationId, out var loc) ? loc.Name : string.Empty;

    private static FloorPlanSummaryDto ToSummaryLocked(StoredFloorPlan plan, string locationName) =>
        new(
            plan.FloorPlanId,
            plan.SiteId,
            plan.LocationId,
            locationName,
            plan.Title,
            plan.CurrentRevisionNumber,
            plan.BackgroundBytes is { Length: > 0 },
            plan.BackgroundContentType,
            plan.BackgroundWidthPx,
            plan.BackgroundHeightPx,
            plan.CanvasWidth,
            plan.CanvasHeight,
            plan.GridSize,
            plan.RowVersion,
            plan.UpdatedAtUtc);
}

public sealed class PostgresLaboratoryMapRepository : ILaboratoryMapRepository
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly IDeviceRepository _deviceRepository;
    private readonly IAssetRepository _assetRepository;
    private readonly ISoftwareRepository _softwareRepository;
    private readonly IFleetIntelligenceRepository _fleetRepository;

    public PostgresLaboratoryMapRepository(
        NpgsqlDataSource dataSource,
        IDeviceRepository deviceRepository,
        IAssetRepository assetRepository,
        ISoftwareRepository softwareRepository,
        IFleetIntelligenceRepository fleetRepository)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _deviceRepository = deviceRepository ?? throw new ArgumentNullException(nameof(deviceRepository));
        _assetRepository = assetRepository ?? throw new ArgumentNullException(nameof(assetRepository));
        _softwareRepository = softwareRepository ?? throw new ArgumentNullException(nameof(softwareRepository));
        _fleetRepository = fleetRepository ?? throw new ArgumentNullException(nameof(fleetRepository));
    }

    public async Task<LocationMutationResult> CreateLocationAsync(
        CreateLocationRequest request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var siteId = request.SiteId.Trim();
        var name = request.Name.Trim();
        var code = request.Code.Trim();
        var description = RepositoryNormalization.NormalizeOptional(request.Description);

        if (!LocationHierarchyValidator.TryParseKind(request.Kind, out var childKind))
        {
            return new LocationMutationResult(
                LabMutationStatus.ValidationFailed,
                null,
                $"Unsupported location kind '{request.Kind}'.");
        }

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        LocationKind? parentKind = null;
        if (request.ParentLocationId.HasValue)
        {
            await using var parentCmd = conn.CreateCommand();
            parentCmd.CommandText = "SELECT site_id, kind FROM lab_locations WHERE location_id = @location_id;";
            parentCmd.Parameters.AddWithValue("location_id", request.ParentLocationId.Value);

            await using var reader = await parentCmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return new LocationMutationResult(
                    LabMutationStatus.ValidationFailed,
                    null,
                    $"Parent location '{request.ParentLocationId.Value:D}' was not found.");
            }

            var parentSiteId = reader.GetString(0);
            var parentKindRaw = reader.GetString(1);

            if (!string.Equals(parentSiteId, siteId, StringComparison.OrdinalIgnoreCase))
            {
                return new LocationMutationResult(
                    LabMutationStatus.ValidationFailed,
                    null,
                    $"Parent location belongs to site '{parentSiteId}', which does not match '{siteId}'.");
            }

            if (!LocationHierarchyValidator.TryParseKind(parentKindRaw, out var parsedParentKind))
            {
                return new LocationMutationResult(
                    LabMutationStatus.ValidationFailed,
                    null,
                    $"Parent location has invalid kind '{parentKindRaw}'.");
            }

            parentKind = parsedParentKind;
        }

        if (!LocationHierarchyValidator.IsValidParent(childKind, parentKind, out var hierarchyError))
        {
            return new LocationMutationResult(
                LabMutationStatus.ValidationFailed,
                null,
                hierarchyError);
        }

        var locationId = Guid.NewGuid();
        try
        {
            await using var insertCmd = conn.CreateCommand();
            insertCmd.CommandText = """
                INSERT INTO lab_locations (
                    location_id, site_id, kind, parent_location_id,
                    name, code, description, created_at_utc, updated_at_utc
                )
                VALUES (
                    @location_id, @site_id, @kind, @parent_location_id,
                    @name, @code, @description, @created_at_utc, @updated_at_utc
                );
                """;
            insertCmd.Parameters.AddWithValue("location_id", locationId);
            insertCmd.Parameters.AddWithValue("site_id", siteId);
            insertCmd.Parameters.AddWithValue("kind", childKind.ToString());
            PostgresMapping.AddNullableParameter(insertCmd, "parent_location_id", request.ParentLocationId);
            insertCmd.Parameters.AddWithValue("name", name);
            insertCmd.Parameters.AddWithValue("code", code);
            PostgresMapping.AddNullableParameter(insertCmd, "description", description);
            insertCmd.Parameters.AddWithValue("created_at_utc", nowUtc);
            insertCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
            await insertCmd.ExecuteNonQueryAsync(cancellationToken);

            var dto = new LocationDto(
                locationId,
                siteId,
                childKind.ToString(),
                request.ParentLocationId,
                name,
                code,
                description,
                nowUtc,
                nowUtc);

            return new LocationMutationResult(LabMutationStatus.Success, dto);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return new LocationMutationResult(
                LabMutationStatus.DuplicateCode,
                null,
                $"Location code '{code}' already exists in site '{siteId}'.");
        }
    }

    public async Task<IReadOnlyList<LocationDto>> ListLocationsAsync(
        string? siteId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();

        var sql = new StringBuilder("""
            SELECT location_id, site_id, kind, parent_location_id, name, code, description, created_at_utc, updated_at_utc
            FROM lab_locations
            WHERE 1=1
            """);

        if (!string.IsNullOrWhiteSpace(siteId))
        {
            sql.Append(" AND lower(site_id) = lower(@site_id)");
            cmd.Parameters.AddWithValue("site_id", siteId.Trim());
        }

        if (!allSites && allowedSiteIds is not null)
        {
            sql.Append(" AND site_id = ANY(@allowed_sites)");
            cmd.Parameters.AddWithValue("allowed_sites", allowedSiteIds.ToArray());
        }

        sql.Append(" ORDER BY lower(site_id) ASC, lower(kind) ASC, lower(name) ASC;");
        cmd.CommandText = sql.ToString();

        var items = new List<LocationDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadLocation(reader));
        }

        return items;
    }

    public async Task<LocationDto?> GetLocationAsync(
        Guid locationId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT location_id, site_id, kind, parent_location_id, name, code, description, created_at_utc, updated_at_utc
            FROM lab_locations
            WHERE location_id = @location_id;
            """;
        cmd.Parameters.AddWithValue("location_id", locationId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadLocation(reader) : null;
    }

    public async Task<FloorPlanSummaryResult> CreateFloorPlanAsync(
        CreateFloorPlanRequest request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var siteId = request.SiteId.Trim();
        var title = request.Title.Trim();
        var unitsLabel = string.IsNullOrWhiteSpace(request.UnitsLabel) ? "px" : request.UnitsLabel.Trim();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        string locationName;
        await using (var locCmd = conn.CreateCommand())
        {
            locCmd.CommandText = "SELECT site_id, name FROM lab_locations WHERE location_id = @location_id;";
            locCmd.Parameters.AddWithValue("location_id", request.LocationId);
            await using var reader = await locCmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return new FloorPlanSummaryResult(
                    LabMutationStatus.NotFound,
                    null,
                    $"Location '{request.LocationId:D}' was not found.");
            }

            var locationSiteId = reader.GetString(0);
            locationName = reader.GetString(1);
            if (!string.Equals(locationSiteId, siteId, StringComparison.OrdinalIgnoreCase))
            {
                return new FloorPlanSummaryResult(
                    LabMutationStatus.ValidationFailed,
                    null,
                    $"Location '{request.LocationId:D}' belongs to site '{locationSiteId}', not '{siteId}'.");
            }
        }

        var floorPlanId = Guid.NewGuid();
        await using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.CommandText = """
                INSERT INTO floor_plans (
                    floor_plan_id, site_id, location_id, title,
                    canvas_width, canvas_height, grid_size, units_label,
                    current_revision_number, row_version, created_at_utc, updated_at_utc
                )
                VALUES (
                    @floor_plan_id, @site_id, @location_id, @title,
                    @canvas_width, @canvas_height, @grid_size, @units_label,
                    0, 1, @created_at_utc, @updated_at_utc
                );
                """;
            insertCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
            insertCmd.Parameters.AddWithValue("site_id", siteId);
            insertCmd.Parameters.AddWithValue("location_id", request.LocationId);
            insertCmd.Parameters.AddWithValue("title", title);
            insertCmd.Parameters.AddWithValue("canvas_width", request.CanvasWidth);
            insertCmd.Parameters.AddWithValue("canvas_height", request.CanvasHeight);
            insertCmd.Parameters.AddWithValue("grid_size", request.GridSize);
            insertCmd.Parameters.AddWithValue("units_label", unitsLabel);
            insertCmd.Parameters.AddWithValue("created_at_utc", nowUtc);
            insertCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
            await insertCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var summary = new FloorPlanSummaryDto(
            floorPlanId,
            siteId,
            request.LocationId,
            locationName,
            title,
            0,
            false,
            null,
            null,
            null,
            request.CanvasWidth,
            request.CanvasHeight,
            request.GridSize,
            1,
            nowUtc);

        return new FloorPlanSummaryResult(LabMutationStatus.Success, summary);
    }

    public async Task<IReadOnlyList<FloorPlanSummaryDto>> ListFloorPlansAsync(
        string? siteId = null,
        Guid? locationId = null,
        IReadOnlySet<string>? allowedSiteIds = null,
        bool allSites = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();

        var sql = new StringBuilder("""
            SELECT fp.floor_plan_id, fp.site_id, fp.location_id, l.name, fp.title,
                   fp.current_revision_number, (fp.background_bytes IS NOT NULL) AS has_background,
                   fp.background_content_type, fp.background_width_px, fp.background_height_px,
                   fp.canvas_width, fp.canvas_height, fp.grid_size, fp.row_version, fp.updated_at_utc
            FROM floor_plans fp
            JOIN lab_locations l ON l.location_id = fp.location_id
            WHERE 1=1
            """);

        if (!string.IsNullOrWhiteSpace(siteId))
        {
            sql.Append(" AND lower(fp.site_id) = lower(@site_id)");
            cmd.Parameters.AddWithValue("site_id", siteId.Trim());
        }

        if (locationId.HasValue)
        {
            sql.Append(" AND fp.location_id = @location_id");
            cmd.Parameters.AddWithValue("location_id", locationId.Value);
        }

        if (!allSites && allowedSiteIds is not null)
        {
            sql.Append(" AND fp.site_id = ANY(@allowed_sites)");
            cmd.Parameters.AddWithValue("allowed_sites", allowedSiteIds.ToArray());
        }

        sql.Append(" ORDER BY lower(fp.site_id) ASC, lower(fp.title) ASC;");
        cmd.CommandText = sql.ToString();

        var items = new List<FloorPlanSummaryDto>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadFloorPlanSummary(reader));
        }

        return items;
    }

    public async Task<FloorPlanSummaryDto?> GetFloorPlanSummaryAsync(
        Guid floorPlanId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        return await LoadSummaryAsync(conn, null, floorPlanId, cancellationToken);
    }

    public async Task<FloorPlanDetailDto?> GetFloorPlanDetailAsync(
        Guid floorPlanId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        FloorPlanSummaryDto? summary;
        var activePlacements = new List<StoredAssetPlacement>();
        var revisions = new List<FloorPlanRevisionSummaryDto>();
        var activelyPlacedPrimaryAssetIds = new HashSet<Guid>();

        await using (var conn = await _dataSource.OpenConnectionAsync(cancellationToken))
        {
            summary = await LoadSummaryAsync(conn, null, floorPlanId, cancellationToken);
            if (summary is null)
            {
                return null;
            }

            await using (var placementsCmd = conn.CreateCommand())
            {
                placementsCmd.CommandText = """
                    SELECT placement_id, floor_plan_id, revision_number, asset_id, linked_device_id,
                           placement_label, normalized_x, normalized_y, rotation_degrees,
                           is_alias, is_active, created_at_utc
                    FROM asset_placements
                    WHERE floor_plan_id = @floor_plan_id AND is_active = TRUE
                    ORDER BY created_at_utc ASC, placement_id ASC;
                    """;
                placementsCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);

                await using var reader = await placementsCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    activePlacements.Add(ReadPlacement(reader));
                }
            }

            await using (var revCmd = conn.CreateCommand())
            {
                revCmd.CommandText = """
                    SELECT r.revision_id, r.floor_plan_id, r.revision_number, r.change_summary,
                           r.created_by_user_sid, r.created_at_utc, COUNT(ap.placement_id)::INTEGER AS placement_count
                    FROM floor_plan_revisions r
                    LEFT JOIN asset_placements ap
                        ON ap.floor_plan_id = r.floor_plan_id AND ap.revision_number = r.revision_number
                    WHERE r.floor_plan_id = @floor_plan_id
                    GROUP BY r.revision_id, r.floor_plan_id, r.revision_number, r.change_summary,
                             r.created_by_user_sid, r.created_at_utc
                    ORDER BY r.revision_number DESC;
                    """;
                revCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);

                await using var reader = await revCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    revisions.Add(new FloorPlanRevisionSummaryDto(
                        reader.GetGuid(0),
                        reader.GetGuid(1),
                        reader.GetInt32(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.GetString(4),
                        reader.GetFieldValue<DateTimeOffset>(5),
                        reader.GetInt32(6)));
                }
            }

            await using (var activePrimaryCmd = conn.CreateCommand())
            {
                activePrimaryCmd.CommandText = """
                    SELECT asset_id
                    FROM asset_placements
                    WHERE is_active = TRUE AND is_alias = FALSE;
                    """;
                await using var reader = await activePrimaryCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    activelyPlacedPrimaryAssetIds.Add(reader.GetGuid(0));
                }
            }
        }

        return await LaboratoryMapOverlayEnricher.BuildDetailAsync(
            summary,
            activePlacements,
            revisions,
            activelyPlacedPrimaryAssetIds,
            _deviceRepository,
            _assetRepository,
            _softwareRepository,
            _fleetRepository,
            nowUtc,
            cancellationToken);
    }

    public async Task<FloorPlanDetailResult> SaveLayoutAsync(
        Guid floorPlanId,
        SaveFloorPlanLayoutRequest request,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!PlacementCoordinateValidator.TryValidateBatch(request.Placements, out var validationError))
        {
            return new FloorPlanDetailResult(LabMutationStatus.ValidationFailed, null, validationError);
        }

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            string siteId;
            int currentRevision;
            long rowVersion;

            await using (var lockCmd = conn.CreateCommand())
            {
                lockCmd.Transaction = tx;
                lockCmd.CommandText = """
                    SELECT site_id, current_revision_number, row_version
                    FROM floor_plans
                    WHERE floor_plan_id = @floor_plan_id
                    FOR UPDATE;
                    """;
                lockCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
                await using var reader = await lockCmd.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new FloorPlanDetailResult(
                        LabMutationStatus.NotFound,
                        null,
                        $"Floor plan '{floorPlanId:D}' was not found.");
                }

                siteId = reader.GetString(0);
                currentRevision = reader.GetInt32(1);
                rowVersion = reader.GetInt64(2);
            }

            if (rowVersion != request.ExpectedRowVersion)
            {
                await tx.RollbackAsync(cancellationToken);
                return new FloorPlanDetailResult(
                    LabMutationStatus.ConcurrencyConflict,
                    null,
                    "Floor plan was modified by another request. Reload and retry with the current RowVersion.");
            }

            var requestedAssetIds = request.Placements.Select(p => p.AssetId).Distinct().ToArray();
            var assetInfo = new Dictionary<Guid, (string SiteId, string AssetNumber, Guid? LinkedDeviceId)>();
            if (requestedAssetIds.Length > 0)
            {
                await using var assetCmd = conn.CreateCommand();
                assetCmd.Transaction = tx;
                assetCmd.CommandText = """
                    SELECT asset_id, site_id, asset_number, linked_device_id
                    FROM assets
                    WHERE asset_id = ANY(@asset_ids);
                    """;
                assetCmd.Parameters.AddWithValue("asset_ids", requestedAssetIds);

                await using var reader = await assetCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    assetInfo[reader.GetGuid(0)] = (
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetGuid(3));
                }
            }

            foreach (var input in request.Placements)
            {
                if (!assetInfo.TryGetValue(input.AssetId, out var info))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new FloorPlanDetailResult(
                        LabMutationStatus.ValidationFailed,
                        null,
                        $"Asset '{input.AssetId:D}' was not found.");
                }

                if (!string.Equals(info.SiteId, siteId, StringComparison.OrdinalIgnoreCase))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new FloorPlanDetailResult(
                        LabMutationStatus.ValidationFailed,
                        null,
                        $"Asset '{info.AssetNumber}' belongs to site '{info.SiteId}', which does not match floor plan site '{siteId}'.");
                }
            }

            var primaryAssetIds = request.Placements
                .Where(p => !p.IsAlias)
                .Select(p => p.AssetId)
                .Distinct()
                .ToArray();

            if (primaryAssetIds.Length > 0)
            {
                await using var conflictCmd = conn.CreateCommand();
                conflictCmd.Transaction = tx;
                conflictCmd.CommandText = """
                    SELECT asset_id, floor_plan_id
                    FROM asset_placements
                    WHERE asset_id = ANY(@asset_ids)
                      AND floor_plan_id <> @floor_plan_id
                      AND is_active = TRUE
                      AND is_alias = FALSE
                    LIMIT 1;
                    """;
                conflictCmd.Parameters.AddWithValue("asset_ids", primaryAssetIds);
                conflictCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);

                await using var reader = await conflictCmd.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    var conflictAssetId = reader.GetGuid(0);
                    var conflictPlanId = reader.GetGuid(1);
                    await tx.RollbackAsync(cancellationToken);
                    return new FloorPlanDetailResult(
                        LabMutationStatus.DuplicatePrimaryPlacement,
                        null,
                        $"Asset '{assetInfo[conflictAssetId].AssetNumber}' already has an active primary placement on floor plan '{conflictPlanId:D}'.");
                }
            }

            var newRevisionNumber = currentRevision + 1;
            var changeSummary = RepositoryNormalization.NormalizeOptional(request.ChangeSummary);

            await using (var deactivateCmd = conn.CreateCommand())
            {
                deactivateCmd.Transaction = tx;
                deactivateCmd.CommandText = """
                    UPDATE asset_placements
                    SET is_active = FALSE
                    WHERE floor_plan_id = @floor_plan_id AND is_active = TRUE;
                    """;
                deactivateCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
                await deactivateCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var revCmd = conn.CreateCommand())
            {
                revCmd.Transaction = tx;
                revCmd.CommandText = """
                    INSERT INTO floor_plan_revisions (
                        revision_id, floor_plan_id, revision_number,
                        change_summary, created_by_user_sid, created_at_utc
                    )
                    VALUES (
                        @revision_id, @floor_plan_id, @revision_number,
                        @change_summary, @created_by_user_sid, @created_at_utc
                    );
                    """;
                revCmd.Parameters.AddWithValue("revision_id", Guid.NewGuid());
                revCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
                revCmd.Parameters.AddWithValue("revision_number", newRevisionNumber);
                PostgresMapping.AddNullableParameter(revCmd, "change_summary", changeSummary);
                revCmd.Parameters.AddWithValue("created_by_user_sid", actorSid);
                revCmd.Parameters.AddWithValue("created_at_utc", nowUtc);
                await revCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var input in request.Placements)
            {
                var linkedDeviceId = input.LinkedDeviceId ?? assetInfo[input.AssetId].LinkedDeviceId;
                await InsertPlacementAsync(
                    conn,
                    tx,
                    new StoredAssetPlacement(
                        Guid.NewGuid(),
                        floorPlanId,
                        newRevisionNumber,
                        input.AssetId,
                        linkedDeviceId,
                        RepositoryNormalization.NormalizeOptional(input.PlacementLabel),
                        input.NormalizedX,
                        input.NormalizedY,
                        input.RotationDegrees,
                        input.IsAlias,
                        IsActive: true,
                        CreatedAtUtc: nowUtc),
                    cancellationToken);
            }

            await using (var bumpCmd = conn.CreateCommand())
            {
                bumpCmd.Transaction = tx;
                bumpCmd.CommandText = """
                    UPDATE floor_plans
                    SET current_revision_number = @revision_number,
                        row_version = row_version + 1,
                        updated_at_utc = @updated_at_utc
                    WHERE floor_plan_id = @floor_plan_id;
                    """;
                bumpCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
                bumpCmd.Parameters.AddWithValue("revision_number", newRevisionNumber);
                bumpCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
                await bumpCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(cancellationToken);
            return new FloorPlanDetailResult(
                LabMutationStatus.DuplicatePrimaryPlacement,
                null,
                "An asset in this layout already has an active primary placement on another floor plan.");
        }

        var detail = await GetFloorPlanDetailAsync(floorPlanId, nowUtc, cancellationToken);
        return new FloorPlanDetailResult(LabMutationStatus.Success, detail);
    }

    public async Task<FloorPlanDetailResult> RevertRevisionAsync(
        Guid floorPlanId,
        RevertFloorPlanRevisionRequest request,
        string actorSid,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        try
        {
            int currentRevision;
            long rowVersion;

            await using (var lockCmd = conn.CreateCommand())
            {
                lockCmd.Transaction = tx;
                lockCmd.CommandText = """
                    SELECT current_revision_number, row_version
                    FROM floor_plans
                    WHERE floor_plan_id = @floor_plan_id
                    FOR UPDATE;
                    """;
                lockCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
                await using var reader = await lockCmd.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new FloorPlanDetailResult(
                        LabMutationStatus.NotFound,
                        null,
                        $"Floor plan '{floorPlanId:D}' was not found.");
                }

                currentRevision = reader.GetInt32(0);
                rowVersion = reader.GetInt64(1);
            }

            if (rowVersion != request.ExpectedRowVersion)
            {
                await tx.RollbackAsync(cancellationToken);
                return new FloorPlanDetailResult(
                    LabMutationStatus.ConcurrencyConflict,
                    null,
                    "Floor plan was modified by another request. Reload and retry with the current RowVersion.");
            }

            await using (var revCheckCmd = conn.CreateCommand())
            {
                revCheckCmd.Transaction = tx;
                revCheckCmd.CommandText = """
                    SELECT 1 FROM floor_plan_revisions
                    WHERE floor_plan_id = @floor_plan_id AND revision_number = @revision_number;
                    """;
                revCheckCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
                revCheckCmd.Parameters.AddWithValue("revision_number", request.TargetRevisionNumber);
                var exists = await revCheckCmd.ExecuteScalarAsync(cancellationToken);
                if (exists is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new FloorPlanDetailResult(
                        LabMutationStatus.RevisionNotFound,
                        null,
                        $"Revision {request.TargetRevisionNumber} was not found for floor plan '{floorPlanId:D}'.");
                }
            }

            var targetPlacements = new List<StoredAssetPlacement>();
            await using (var loadPlacementsCmd = conn.CreateCommand())
            {
                loadPlacementsCmd.Transaction = tx;
                loadPlacementsCmd.CommandText = """
                    SELECT placement_id, floor_plan_id, revision_number, asset_id, linked_device_id,
                           placement_label, normalized_x, normalized_y, rotation_degrees,
                           is_alias, is_active, created_at_utc
                    FROM asset_placements
                    WHERE floor_plan_id = @floor_plan_id AND revision_number = @revision_number;
                    """;
                loadPlacementsCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
                loadPlacementsCmd.Parameters.AddWithValue("revision_number", request.TargetRevisionNumber);

                await using var reader = await loadPlacementsCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    targetPlacements.Add(ReadPlacement(reader));
                }
            }

            var primaryAssetIds = targetPlacements
                .Where(p => !p.IsAlias)
                .Select(p => p.AssetId)
                .Distinct()
                .ToArray();

            if (primaryAssetIds.Length > 0)
            {
                await using var conflictCmd = conn.CreateCommand();
                conflictCmd.Transaction = tx;
                conflictCmd.CommandText = """
                    SELECT asset_id, floor_plan_id
                    FROM asset_placements
                    WHERE asset_id = ANY(@asset_ids)
                      AND floor_plan_id <> @floor_plan_id
                      AND is_active = TRUE
                      AND is_alias = FALSE
                    LIMIT 1;
                    """;
                conflictCmd.Parameters.AddWithValue("asset_ids", primaryAssetIds);
                conflictCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);

                await using var reader = await conflictCmd.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    var conflictAssetId = reader.GetGuid(0);
                    var conflictPlanId = reader.GetGuid(1);
                    await tx.RollbackAsync(cancellationToken);
                    return new FloorPlanDetailResult(
                        LabMutationStatus.DuplicatePrimaryPlacement,
                        null,
                        $"Cannot revert: asset '{conflictAssetId:D}' currently has an active primary placement on floor plan '{conflictPlanId:D}'.");
                }
            }

            var newRevisionNumber = currentRevision + 1;

            await using (var deactivateCmd = conn.CreateCommand())
            {
                deactivateCmd.Transaction = tx;
                deactivateCmd.CommandText = """
                    UPDATE asset_placements
                    SET is_active = FALSE
                    WHERE floor_plan_id = @floor_plan_id AND is_active = TRUE;
                    """;
                deactivateCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
                await deactivateCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            var summaryText = string.IsNullOrWhiteSpace(request.Reason)
                ? $"Reverted to revision {request.TargetRevisionNumber}"
                : $"Reverted to revision {request.TargetRevisionNumber}: {request.Reason.Trim()}";

            await using (var revCmd = conn.CreateCommand())
            {
                revCmd.Transaction = tx;
                revCmd.CommandText = """
                    INSERT INTO floor_plan_revisions (
                        revision_id, floor_plan_id, revision_number,
                        change_summary, created_by_user_sid, created_at_utc
                    )
                    VALUES (
                        @revision_id, @floor_plan_id, @revision_number,
                        @change_summary, @created_by_user_sid, @created_at_utc
                    );
                    """;
                revCmd.Parameters.AddWithValue("revision_id", Guid.NewGuid());
                revCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
                revCmd.Parameters.AddWithValue("revision_number", newRevisionNumber);
                revCmd.Parameters.AddWithValue("change_summary", summaryText);
                revCmd.Parameters.AddWithValue("created_by_user_sid", actorSid);
                revCmd.Parameters.AddWithValue("created_at_utc", nowUtc);
                await revCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var target in targetPlacements)
            {
                await InsertPlacementAsync(
                    conn,
                    tx,
                    target with
                    {
                        PlacementId = Guid.NewGuid(),
                        RevisionNumber = newRevisionNumber,
                        IsActive = true,
                        CreatedAtUtc = nowUtc
                    },
                    cancellationToken);
            }

            await using (var bumpCmd = conn.CreateCommand())
            {
                bumpCmd.Transaction = tx;
                bumpCmd.CommandText = """
                    UPDATE floor_plans
                    SET current_revision_number = @revision_number,
                        row_version = row_version + 1,
                        updated_at_utc = @updated_at_utc
                    WHERE floor_plan_id = @floor_plan_id;
                    """;
                bumpCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
                bumpCmd.Parameters.AddWithValue("revision_number", newRevisionNumber);
                bumpCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);
                await bumpCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(cancellationToken);
            return new FloorPlanDetailResult(
                LabMutationStatus.DuplicatePrimaryPlacement,
                null,
                "Cannot revert because an asset in the target revision already has an active primary placement on another floor plan.");
        }

        var detail = await GetFloorPlanDetailAsync(floorPlanId, nowUtc, cancellationToken);
        return new FloorPlanDetailResult(LabMutationStatus.Success, detail);
    }

    public async Task<FloorPlanSummaryDto?> SetBackgroundAsync(
        Guid floorPlanId,
        byte[] imageBytes,
        string contentType,
        int widthPx,
        int heightPx,
        string sha256Hex,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using (var updateCmd = conn.CreateCommand())
        {
            updateCmd.CommandText = """
                UPDATE floor_plans
                SET background_bytes = @background_bytes,
                    background_content_type = @background_content_type,
                    background_width_px = @background_width_px,
                    background_height_px = @background_height_px,
                    background_sha256 = @background_sha256,
                    row_version = row_version + 1,
                    updated_at_utc = @updated_at_utc
                WHERE floor_plan_id = @floor_plan_id;
                """;
            updateCmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);
            updateCmd.Parameters.AddWithValue("background_bytes", imageBytes);
            updateCmd.Parameters.AddWithValue("background_content_type", contentType);
            updateCmd.Parameters.AddWithValue("background_width_px", widthPx);
            updateCmd.Parameters.AddWithValue("background_height_px", heightPx);
            updateCmd.Parameters.AddWithValue("background_sha256", sha256Hex);
            updateCmd.Parameters.AddWithValue("updated_at_utc", nowUtc);

            var rows = await updateCmd.ExecuteNonQueryAsync(cancellationToken);
            if (rows == 0)
            {
                return null;
            }
        }

        return await LoadSummaryAsync(conn, null, floorPlanId, cancellationToken);
    }

    public async Task<FloorPlanBackgroundData?> GetBackgroundAsync(
        Guid floorPlanId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT floor_plan_id, site_id, background_bytes, background_content_type, background_sha256
            FROM floor_plans
            WHERE floor_plan_id = @floor_plan_id
              AND background_bytes IS NOT NULL
              AND background_content_type IS NOT NULL;
            """;
        cmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new FloorPlanBackgroundData(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetFieldValue<byte[]>(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? string.Empty : reader.GetString(4));
    }

    private static async Task<FloorPlanSummaryDto?> LoadSummaryAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid floorPlanId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT fp.floor_plan_id, fp.site_id, fp.location_id, l.name, fp.title,
                   fp.current_revision_number, (fp.background_bytes IS NOT NULL) AS has_background,
                   fp.background_content_type, fp.background_width_px, fp.background_height_px,
                   fp.canvas_width, fp.canvas_height, fp.grid_size, fp.row_version, fp.updated_at_utc
            FROM floor_plans fp
            JOIN lab_locations l ON l.location_id = fp.location_id
            WHERE fp.floor_plan_id = @floor_plan_id;
            """;
        cmd.Parameters.AddWithValue("floor_plan_id", floorPlanId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadFloorPlanSummary(reader) : null;
    }

    private static async Task InsertPlacementAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        StoredAssetPlacement placement,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO asset_placements (
                placement_id, floor_plan_id, revision_number, asset_id, linked_device_id,
                placement_label, normalized_x, normalized_y, rotation_degrees,
                is_alias, is_active, created_at_utc
            )
            VALUES (
                @placement_id, @floor_plan_id, @revision_number, @asset_id, @linked_device_id,
                @placement_label, @normalized_x, @normalized_y, @rotation_degrees,
                @is_alias, @is_active, @created_at_utc
            );
            """;
        cmd.Parameters.AddWithValue("placement_id", placement.PlacementId);
        cmd.Parameters.AddWithValue("floor_plan_id", placement.FloorPlanId);
        cmd.Parameters.AddWithValue("revision_number", placement.RevisionNumber);
        cmd.Parameters.AddWithValue("asset_id", placement.AssetId);
        PostgresMapping.AddNullableParameter(cmd, "linked_device_id", placement.LinkedDeviceId);
        PostgresMapping.AddNullableParameter(cmd, "placement_label", placement.PlacementLabel);
        cmd.Parameters.AddWithValue("normalized_x", placement.NormalizedX);
        cmd.Parameters.AddWithValue("normalized_y", placement.NormalizedY);
        cmd.Parameters.AddWithValue("rotation_degrees", placement.RotationDegrees);
        cmd.Parameters.AddWithValue("is_alias", placement.IsAlias);
        cmd.Parameters.AddWithValue("is_active", placement.IsActive);
        cmd.Parameters.AddWithValue("created_at_utc", placement.CreatedAtUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static LocationDto ReadLocation(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetFieldValue<DateTimeOffset>(7),
            reader.GetFieldValue<DateTimeOffset>(8));

    private static FloorPlanSummaryDto ReadFloorPlanSummary(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetGuid(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetBoolean(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetInt32(8),
            reader.IsDBNull(9) ? null : reader.GetInt32(9),
            reader.GetInt32(10),
            reader.GetInt32(11),
            reader.GetInt32(12),
            reader.GetInt64(13),
            reader.GetFieldValue<DateTimeOffset>(14));

    private static StoredAssetPlacement ReadPlacement(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetInt32(2),
            reader.GetGuid(3),
            reader.IsDBNull(4) ? null : reader.GetGuid(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetDouble(6),
            reader.GetDouble(7),
            reader.GetDouble(8),
            reader.GetBoolean(9),
            reader.GetBoolean(10),
            reader.GetFieldValue<DateTimeOffset>(11));
}
