namespace Hive.Contracts;

public sealed record CreateLocationRequest(
    string SiteId,
    string Kind,
    Guid? ParentLocationId,
    string Name,
    string Code,
    string? Description = null);

public sealed record LocationDto(
    Guid LocationId,
    string SiteId,
    string Kind,
    Guid? ParentLocationId,
    string Name,
    string Code,
    string? Description,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record CreateFloorPlanRequest(
    string SiteId,
    Guid LocationId,
    string Title,
    int CanvasWidth = 1600,
    int CanvasHeight = 1000,
    int GridSize = 20,
    string UnitsLabel = "px");

public sealed record AssetPlacementInputDto(
    Guid AssetId,
    string? PlacementLabel,
    double NormalizedX,
    double NormalizedY,
    double RotationDegrees = 0,
    bool IsAlias = false,
    Guid? LinkedDeviceId = null);

public sealed record SaveFloorPlanLayoutRequest(
    string? ChangeSummary,
    long ExpectedRowVersion,
    IReadOnlyList<AssetPlacementInputDto> Placements);

public sealed record RevertFloorPlanRevisionRequest(
    int TargetRevisionNumber,
    string Reason,
    long ExpectedRowVersion);

public sealed record AssetPlacementOverlayDto(
    Guid PlacementId,
    Guid FloorPlanId,
    int RevisionNumber,
    Guid AssetId,
    string AssetNumber,
    string AssetCategory,
    string AssetStatus,
    string AssetCondition,
    string? AllocatedUserSid,
    Guid? LinkedDeviceId,
    string? PlacementLabel,
    double NormalizedX,
    double NormalizedY,
    double RotationDegrees,
    bool IsAlias,
    string ConnectivityState,
    string ProtectionState,
    string HealthSeverity,
    string ComplianceStatus,
    bool IsStale,
    DateTimeOffset? LastSeenAtUtc);

public sealed record FloorPlanRevisionSummaryDto(
    Guid RevisionId,
    Guid FloorPlanId,
    int RevisionNumber,
    string? ChangeSummary,
    string CreatedByUserSid,
    DateTimeOffset CreatedAtUtc,
    int PlacementCount);

public sealed record FloorPlanSummaryDto(
    Guid FloorPlanId,
    string SiteId,
    Guid LocationId,
    string LocationName,
    string Title,
    int CurrentRevisionNumber,
    bool HasBackgroundImage,
    string? BackgroundContentType,
    int? BackgroundWidthPx,
    int? BackgroundHeightPx,
    int CanvasWidth,
    int CanvasHeight,
    int GridSize,
    long RowVersion,
    DateTimeOffset UpdatedAtUtc);

public sealed record FloorPlanDetailDto(
    FloorPlanSummaryDto Summary,
    IReadOnlyList<AssetPlacementOverlayDto> Placements,
    IReadOnlyList<AssetSummaryDto> UnplacedAssets,
    IReadOnlyList<FloorPlanRevisionSummaryDto> Revisions);
