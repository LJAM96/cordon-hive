using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cordon.Shared.Windows;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Hive.Domain.Laboratory;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public sealed partial class PlacementItemViewModel : ObservableObject
{
    public PlacementItemViewModel(AssetPlacementOverlayDto dto)
    {
        PlacementId = dto.PlacementId;
        FloorPlanId = dto.FloorPlanId;
        RevisionNumber = dto.RevisionNumber;
        AssetId = dto.AssetId;
        AssetNumber = dto.AssetNumber;
        AssetCategory = dto.AssetCategory;
        AssetStatus = dto.AssetStatus;
        AssetCondition = dto.AssetCondition;
        AllocatedUserSid = dto.AllocatedUserSid;
        LinkedDeviceId = dto.LinkedDeviceId;
        IsAlias = dto.IsAlias;
        ConnectivityState = dto.ConnectivityState;
        ProtectionState = dto.ProtectionState;
        HealthSeverity = dto.HealthSeverity;
        ComplianceStatus = dto.ComplianceStatus;
        IsStale = dto.IsStale;
        LastSeenAtUtc = dto.LastSeenAtUtc;

        PlacementLabel = dto.PlacementLabel ?? string.Empty;
        NormalizedX = dto.NormalizedX;
        NormalizedY = dto.NormalizedY;
        RotationDegrees = dto.RotationDegrees;
    }

    public PlacementItemViewModel(
        AssetSummaryDto asset,
        Guid floorPlanId,
        int revisionNumber,
        double normalizedX,
        double normalizedY,
        bool isAlias = false,
        string? placementLabel = null)
    {
        PlacementId = Guid.NewGuid();
        FloorPlanId = floorPlanId;
        RevisionNumber = revisionNumber;
        AssetId = asset.AssetId;
        AssetNumber = asset.AssetNumber;
        AssetCategory = asset.Category;
        AssetStatus = asset.Status;
        AssetCondition = asset.Condition;
        AllocatedUserSid = asset.AllocatedUserSid;
        LinkedDeviceId = asset.LinkedDeviceId;
        IsAlias = isAlias;
        ConnectivityState = asset.LinkedDeviceId.HasValue ? "Offline" : "Unlinked";
        ProtectionState = "Unknown";
        HealthSeverity = "Unknown";
        ComplianceStatus = "Unknown";
        IsStale = true;
        LastSeenAtUtc = null;

        PlacementLabel = placementLabel ?? asset.LocationLabel ?? string.Empty;
        NormalizedX = normalizedX;
        NormalizedY = normalizedY;
        RotationDegrees = 0;
    }

    public Guid PlacementId { get; }
    public Guid FloorPlanId { get; }
    public int RevisionNumber { get; }
    public Guid AssetId { get; }
    public string AssetNumber { get; }
    public string AssetCategory { get; }
    public string AssetStatus { get; }
    public string AssetCondition { get; }
    public string? AllocatedUserSid { get; }
    public Guid? LinkedDeviceId { get; }
    public bool IsAlias { get; }
    public string ConnectivityState { get; }
    public string ProtectionState { get; }
    public string HealthSeverity { get; }
    public string ComplianceStatus { get; }
    public bool IsStale { get; }
    public DateTimeOffset? LastSeenAtUtc { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayTitle))]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    public partial string PlacementLabel { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NormalizedXDisplay))]
    [NotifyPropertyChangedFor(nameof(CoordinatesText))]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    public partial double NormalizedX { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NormalizedYDisplay))]
    [NotifyPropertyChangedFor(nameof(CoordinatesText))]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    public partial double NormalizedY { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RotationDisplay))]
    [NotifyPropertyChangedFor(nameof(CoordinatesText))]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    public partial double RotationDegrees { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayBadgeText))]
    [NotifyPropertyChangedFor(nameof(HasOverlayVisibility))]
    public partial string ResourcesOverlayText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayBadgeText))]
    [NotifyPropertyChangedFor(nameof(HasOverlayVisibility))]
    public partial string OperationsOverlayText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayBadgeText))]
    [NotifyPropertyChangedFor(nameof(HasOverlayVisibility))]
    public partial bool ShowResourcesOverlayOnMarker { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayBadgeText))]
    [NotifyPropertyChangedFor(nameof(HasOverlayVisibility))]
    public partial bool ShowOperationsOverlayOnMarker { get; set; }

    public string OverlayBadgeText
    {
        get
        {
            var parts = new List<string>(2);
            if (ShowResourcesOverlayOnMarker && !string.IsNullOrWhiteSpace(ResourcesOverlayText))
            {
                parts.Add(ResourcesOverlayText);
            }

            if (ShowOperationsOverlayOnMarker && !string.IsNullOrWhiteSpace(OperationsOverlayText))
            {
                parts.Add(OperationsOverlayText);
            }

            return string.Join(" · ", parts);
        }
    }

    public Visibility HasOverlayVisibility =>
        string.IsNullOrWhiteSpace(OverlayBadgeText) ? Visibility.Collapsed : Visibility.Visible;

    public string DisplayTitle => string.IsNullOrWhiteSpace(PlacementLabel)
        ? (IsAlias ? $"{AssetNumber} (Alias)" : AssetNumber)
        : (IsAlias ? $"{AssetNumber} · {PlacementLabel} (Alias)" : $"{AssetNumber} · {PlacementLabel}");

    public string NormalizedXDisplay => $"{NormalizedX:0.000}";
    public string NormalizedYDisplay => $"{NormalizedY:0.000}";
    public string RotationDisplay => $"{RotationDegrees:0.#}°";
    public string CoordinatesText => $"({NormalizedX:0.000}, {NormalizedY:0.000}) · {RotationDegrees:0.#}°";
    public string LastSeenLocalText => LastSeenAtUtc is { } seen ? seen.ToLocalTime().ToString("g") : "Never";

    public string StaleBadgeText => IsStale
        ? $"Stale · Last seen {LastSeenLocalText}"
        : $"Live · Last seen {LastSeenLocalText}";

    public string LiveStateSummaryText =>
        $"Connectivity: {ConnectivityState} · Protection: {ProtectionState} · Health: {HealthSeverity} · Compliance: {ComplianceStatus}";

    public string BadgeTagText => IsStale ? $"{ConnectivityState} (Stale)" : ConnectivityState;

    public string StatusGlyph
    {
        get
        {
            if (HealthSeverity.Equals("Critical", StringComparison.OrdinalIgnoreCase) ||
                HealthSeverity.Equals("Error", StringComparison.OrdinalIgnoreCase))
            {
                return "\uE783";
            }

            if (ConnectivityState.Equals("Offline", StringComparison.OrdinalIgnoreCase))
            {
                return "\uE711";
            }

            if (IsStale ||
                ConnectivityState.Equals("Stale", StringComparison.OrdinalIgnoreCase) ||
                HealthSeverity.Equals("Warning", StringComparison.OrdinalIgnoreCase) ||
                ProtectionState.Equals("Warning", StringComparison.OrdinalIgnoreCase) ||
                ProtectionState.Equals("Unprotected", StringComparison.OrdinalIgnoreCase))
            {
                return "\uE7BA";
            }

            if (ConnectivityState.Equals("Online", StringComparison.OrdinalIgnoreCase))
            {
                return "\uE73E";
            }

            return "\uE9CE";
        }
    }

    public bool HasLinkedDevice => LinkedDeviceId is { } id && id != Guid.Empty;

    public string LinkedDeviceText => HasLinkedDevice
        ? $"Workstation: {LinkedDeviceId:D}"
        : "No linked workstation";

    public string AccessibilityName =>
        $"{AssetNumber}, {AssetCategory}, {(string.IsNullOrWhiteSpace(PlacementLabel) ? "No label" : PlacementLabel)}, " +
        $"Connectivity {ConnectivityState}, Protection {ProtectionState}, Health {HealthSeverity}, Compliance {ComplianceStatus}, " +
        $"{(IsStale ? "Stale telemetry" : "Current telemetry")}, Last seen {LastSeenLocalText}, " +
        $"Coordinates X {NormalizedX:0.000} Y {NormalizedY:0.000}, Rotation {RotationDegrees:0.#} degrees" +
        (IsAlias ? ", Alias marker" : string.Empty);

    public AssetPlacementInputDto ToInputDto() =>
        new(
            AssetId: AssetId,
            PlacementLabel: string.IsNullOrWhiteSpace(PlacementLabel) ? null : PlacementLabel.Trim(),
            NormalizedX: NormalizedX,
            NormalizedY: NormalizedY,
            RotationDegrees: RotationDegrees,
            IsAlias: IsAlias,
            LinkedDeviceId: LinkedDeviceId);
}

public sealed class LocationListItemViewModel
{
    public LocationListItemViewModel(LocationDto dto)
    {
        Dto = dto;
        LocationId = dto.LocationId;
        DisplayLabel = $"{dto.Name} [{dto.Kind}] · {dto.Code} ({dto.SiteId})";
    }

    public LocationDto Dto { get; }
    public Guid LocationId { get; }
    public string DisplayLabel { get; }
}

public sealed class ParentLocationOptionViewModel
{
    public ParentLocationOptionViewModel(Guid? locationId, string displayLabel, LocationDto? dto = null)
    {
        LocationId = locationId;
        DisplayLabel = displayLabel;
        Dto = dto;
    }

    public Guid? LocationId { get; }
    public string DisplayLabel { get; }
    public LocationDto? Dto { get; }
}

public sealed class FloorPlanListItemViewModel
{
    public FloorPlanListItemViewModel(FloorPlanSummaryDto summary)
    {
        Summary = summary;
        FloorPlanId = summary.FloorPlanId;
        DisplayLabel = $"{summary.Title} — {summary.LocationName} ({summary.SiteId}) · r{summary.CurrentRevisionNumber}";
    }

    public FloorPlanSummaryDto Summary { get; }
    public Guid FloorPlanId { get; }
    public string DisplayLabel { get; }
}

public sealed class UnplacedAssetItemViewModel
{
    public UnplacedAssetItemViewModel(AssetSummaryDto dto)
    {
        Dto = dto;
        AssetId = dto.AssetId;
        DisplayLabel = $"{dto.AssetNumber} · {dto.Category} ({dto.Status})";
        AutomationName = $"{dto.AssetNumber}, {dto.Category}, Status {dto.Status}, Site {dto.SiteId}";
    }

    public AssetSummaryDto Dto { get; }
    public Guid AssetId { get; }
    public string DisplayLabel { get; }
    public string AutomationName { get; }
}

public sealed class RevisionItemViewModel
{
    public RevisionItemViewModel(FloorPlanRevisionSummaryDto dto)
    {
        Dto = dto;
        RevisionNumber = dto.RevisionNumber;
        HeaderText = $"Revision {dto.RevisionNumber} · {dto.PlacementCount} markers";
        DetailText = $"{dto.CreatedAtUtc.ToLocalTime():g} by {dto.CreatedByUserSid}" +
                     (string.IsNullOrWhiteSpace(dto.ChangeSummary) ? string.Empty : $" — {dto.ChangeSummary}");
        AutomationName = $"{HeaderText}, {DetailText}";
    }

    public FloorPlanRevisionSummaryDto Dto { get; }
    public int RevisionNumber { get; }
    public string HeaderText { get; }
    public string DetailText { get; }
    public string AutomationName { get; }
}

public sealed class LocationFilterOption
{
    public LocationFilterOption(Guid? locationId, string displayLabel, Guid? parentLocationId = null)
    {
        LocationId = locationId;
        DisplayLabel = displayLabel;
        ParentLocationId = parentLocationId;
    }

    public Guid? LocationId { get; }
    public string DisplayLabel { get; }
    public Guid? ParentLocationId { get; }
    public override string ToString() => DisplayLabel;
}

public sealed partial class LaboratoryViewModel : ObservableObject, IAuthStateResettable
{
    public const double MinZoom = LaboratoryMapGeometry.MinZoom;
    public const double MaxZoom = LaboratoryMapGeometry.MaxZoom;
    public const string AllSitesOption = "All Sites";

    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private readonly List<FloorPlanSummaryDto> _allFloorPlans = [];
    private readonly List<LocationDto> _allLocations = [];
    private ActorIdentity? _currentActor;
    private bool _suppressSelectionReload;

    public string[] LocationKindOptions { get; } =
    [
        nameof(LocationKind.Site),
        nameof(LocationKind.Building),
        nameof(LocationKind.Floor),
        nameof(LocationKind.Room),
        nameof(LocationKind.Zone)
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyPropertyChangedFor(nameof(LoadingVisibility))]
    [NotifyCanExecuteChangedFor(nameof(CreateLocationCommand))]
    [NotifyCanExecuteChangedFor(nameof(CreateFloorPlanCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveLayoutCommand))]
    [NotifyCanExecuteChangedFor(nameof(RevertRevisionCommand))]
    [NotifyCanExecuteChangedFor(nameof(PlaceSelectedAssetCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddAliasPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeLeftCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeRightCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeDownCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplySelectedMarkerEditsCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingActive))]
    [NotifyPropertyChangedFor(nameof(EditControlsActiveVisibility))]
    [NotifyPropertyChangedFor(nameof(ViewModeControlsVisibility))]
    [NotifyCanExecuteChangedFor(nameof(SaveLayoutCommand))]
    [NotifyCanExecuteChangedFor(nameof(PlaceSelectedAssetCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddAliasPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeLeftCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeRightCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeDownCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplySelectedMarkerEditsCommand))]
    public partial bool IsEditMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LayoutConflictVisibility))]
    public partial bool HasLayoutConflict { get; set; }

    [ObservableProperty]
    public partial bool ShowResourcesOverlay { get; set; }

    [ObservableProperty]
    public partial bool ShowOperationsOverlay { get; set; }

    [ObservableProperty]
    public partial bool CanViewOperationsOverlay { get; set; }

    [ObservableProperty]
    public partial Visibility OperationsOverlayToggleVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial LocationFilterOption? SelectedLocationFilter { get; set; }

    [ObservableProperty]
    public partial string RoleScopeSummaryText { get; set; } = "Checking permissions...";

    [ObservableProperty]
    public partial string LastRefreshedLocalText { get; set; } = "Never";

    [ObservableProperty]
    public partial bool IsFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity FeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string FeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FeedbackMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateLocationCommand))]
    [NotifyCanExecuteChangedFor(nameof(CreateFloorPlanCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveLayoutCommand))]
    [NotifyCanExecuteChangedFor(nameof(RevertRevisionCommand))]
    [NotifyCanExecuteChangedFor(nameof(PlaceSelectedAssetCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddAliasPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeLeftCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeRightCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeDownCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplySelectedMarkerEditsCommand))]
    public partial bool CanEditLaboratoryMap { get; set; }

    [ObservableProperty]
    public partial Visibility EditorControlsVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility ReadOnlyNoticeVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyFloorPlansVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyPlacementsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial string SelectedSiteFilter { get; set; } = AllSitesOption;

    [ObservableProperty]
    public partial FloorPlanListItemViewModel? SelectedFloorPlan { get; set; }

    [ObservableProperty]
    public partial FloorPlanDetailDto? CurrentFloorPlanDetail { get; set; }

    [ObservableProperty]
    public partial string FloorPlanHeaderText { get; set; } = "No floor plan selected";

    [ObservableProperty]
    public partial string FloorPlanMetaText { get; set; } = "Select or create a floor plan to inspect and edit asset placements.";

    [ObservableProperty]
    public partial string BackgroundStatusText { get; set; } = "No background image uploaded";

    [ObservableProperty]
    public partial byte[]? BackgroundImageBytes { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScaledCanvasWidth))]
    public partial int CanvasWidth { get; set; } = 1600;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScaledCanvasHeight))]
    public partial int CanvasHeight { get; set; } = 1000;

    [ObservableProperty]
    public partial int GridSize { get; set; } = 20;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZoomLabelText))]
    [NotifyPropertyChangedFor(nameof(ScaledCanvasWidth))]
    [NotifyPropertyChangedFor(nameof(ScaledCanvasHeight))]
    public partial double Zoom { get; set; } = 1.0;

    [ObservableProperty]
    public partial bool ShowGridLines { get; set; } = true;

    [ObservableProperty]
    public partial bool IsSnapToGridEnabled { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnsavedChangesVisibility))]
    public partial bool HasUnsavedChanges { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveLayoutCommand))]
    public partial string LayoutChangeSummary { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddAliasPlacementCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeLeftCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeRightCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(NudgeDownCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplySelectedMarkerEditsCommand))]
    [NotifyCanExecuteChangedFor(nameof(NavigateToWorkstationCommand))]
    [NotifyCanExecuteChangedFor(nameof(NavigateToAssetsCommand))]
    public partial PlacementItemViewModel? SelectedPlacement { get; set; }

    [ObservableProperty]
    public partial string SelectedMarkerHeaderText { get; set; } = "No marker selected";

    [ObservableProperty]
    public partial string SelectedMarkerDetailText { get; set; } = "Select a marker on the floor plan canvas or in the accessible list.";

    [ObservableProperty]
    public partial string EditMarkerLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EditMarkerXText { get; set; } = "0.500";

    [ObservableProperty]
    public partial string EditMarkerYText { get; set; } = "0.500";

    [ObservableProperty]
    public partial string EditMarkerRotationText { get; set; } = "0";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlaceSelectedAssetCommand))]
    public partial UnplacedAssetItemViewModel? SelectedUnplacedAsset { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RevertRevisionCommand))]
    public partial RevisionItemViewModel? SelectedRevision { get; set; }

    [ObservableProperty]
    public partial string RevertReason { get; set; } = string.Empty;

    // Create Location form
    [ObservableProperty]
    public partial string NewLocationSiteId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewLocationKind { get; set; } = nameof(LocationKind.Room);

    [ObservableProperty]
    public partial ParentLocationOptionViewModel? SelectedParentLocation { get; set; }

    [ObservableProperty]
    public partial string NewLocationName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewLocationCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewLocationDescription { get; set; } = string.Empty;

    // Create Floor Plan form
    [ObservableProperty]
    public partial string NewFloorPlanSiteId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial LocationListItemViewModel? SelectedNewFloorPlanLocation { get; set; }

    [ObservableProperty]
    public partial string NewFloorPlanTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewFloorPlanWidthText { get; set; } = "1600";

    [ObservableProperty]
    public partial string NewFloorPlanHeightText { get; set; } = "1000";

    [ObservableProperty]
    public partial string NewFloorPlanGridSizeText { get; set; } = "20";

    public bool IsNotBusy => !IsBusy;
    // Skeleton only until the first load completes; later refreshes keep the current content on screen
    // instead of inserting the skeleton above it (which shifted the layout and read as flashing).
    private bool _hasCompletedInitialLoad;
    private bool IsInitialLoad => IsBusy && !_hasCompletedInitialLoad;
    public Visibility LoadingVisibility => IsInitialLoad ? Visibility.Visible : Visibility.Collapsed;

    partial void OnIsBusyChanged(bool value)
    {
        if (!value)
        {
            _hasCompletedInitialLoad = true;
        }
    }
    public bool ReduceMotion => AppThemeService.IsReducedMotionEffective(App.Settings);
    public bool IsEditingActive => CanEditLaboratoryMap && IsEditMode;
    public Visibility EditControlsActiveVisibility => IsEditingActive ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ViewModeControlsVisibility => CanEditLaboratoryMap && !IsEditMode ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LayoutConflictVisibility => HasLayoutConflict ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UnsavedChangesVisibility => HasUnsavedChanges ? Visibility.Visible : Visibility.Collapsed;
    public string ZoomLabelText => $"{Zoom:0.00}x";
    public double ScaledCanvasWidth => Math.Max(1.0, CanvasWidth) * LaboratoryMapGeometry.ClampZoom(Zoom);
    public double ScaledCanvasHeight => Math.Max(1.0, CanvasHeight) * LaboratoryMapGeometry.ClampZoom(Zoom);

    public ObservableCollection<string> SiteFilterOptions { get; } = [AllSitesOption];
    public ObservableCollection<LocationFilterOption> LocationFilterOptions { get; } = [];
    public ObservableCollection<LocationListItemViewModel> Locations { get; } = [];
    public ObservableCollection<ParentLocationOptionViewModel> ParentLocationOptions { get; } = [];
    public ObservableCollection<FloorPlanListItemViewModel> FloorPlans { get; } = [];
    public ObservableCollection<PlacementItemViewModel> Placements { get; } = [];
    public ObservableCollection<UnplacedAssetItemViewModel> UnplacedAssets { get; } = [];
    public ObservableCollection<RevisionItemViewModel> Revisions { get; } = [];

    public LaboratoryViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
    }

    public void ClearSensitiveState() => ApplyUnauthenticatedState();

    partial void OnZoomChanged(double value)
    {
        var clamped = LaboratoryMapGeometry.ClampZoom(value);
        if (Math.Abs(clamped - value) > 0.0001)
        {
            Zoom = clamped;
        }
    }

    partial void OnSelectedSiteFilterChanged(string value)
    {
        if (!_suppressSelectionReload && _currentActor is not null)
        {
            _ = ReloadCataloguesAsync();
        }
    }

    partial void OnSelectedLocationFilterChanged(LocationFilterOption? value)
    {
        if (!_suppressSelectionReload)
        {
            ApplyFloorPlanLocationFilter(SelectedFloorPlan?.FloorPlanId);
        }
    }

    partial void OnShowResourcesOverlayChanged(bool value)
    {
        _ = RefreshPlacementOverlaysAsync();
    }

    partial void OnShowOperationsOverlayChanged(bool value)
    {
        _ = RefreshPlacementOverlaysAsync();
    }

    [RelayCommand]
    private void EnterEditMode()
    {
        if (!CanEditLaboratoryMap)
        {
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", "Supervisor or Administrator permissions are required to edit floor plans.");
            return;
        }

        IsEditMode = true;
    }

    public async Task CancelEditModeAsync()
    {
        IsEditMode = false;
        HasUnsavedChanges = false;
        HasLayoutConflict = false;
        await LoadSelectedFloorPlanDetailAsync(CurrentFloorPlanDetail?.Summary.FloorPlanId ?? SelectedFloorPlan?.FloorPlanId);
    }

    [RelayCommand]
    private async Task ReloadLatestFloorPlanAsync()
    {
        HasLayoutConflict = false;
        HasUnsavedChanges = false;
        IsEditMode = false;
        await LoadSelectedFloorPlanDetailAsync(CurrentFloorPlanDetail?.Summary.FloorPlanId ?? SelectedFloorPlan?.FloorPlanId);
    }

    partial void OnSelectedFloorPlanChanged(FloorPlanListItemViewModel? value)
    {
        if (!_suppressSelectionReload)
        {
            _ = LoadSelectedFloorPlanDetailAsync(value?.FloorPlanId);
        }
    }

    partial void OnSelectedPlacementChanged(PlacementItemViewModel? value)
    {
        SyncSelectedPlacementEditor(value);
    }

    [RelayCommand]
    public Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            var me = await ResolveCurrentUserAsync();
            if (me is null)
            {
                ApplyUnauthenticatedState();
                return;
            }

            _currentActor = ToActorIdentity(me);
            UpdateCapabilities(_currentActor);
            PopulateSiteFilters(me);

            if (string.IsNullOrWhiteSpace(NewLocationSiteId) && me.AllowedSiteIds.Count > 0)
            {
                NewLocationSiteId = me.AllowedSiteIds[0];
            }

            if (string.IsNullOrWhiteSpace(NewFloorPlanSiteId) && me.AllowedSiteIds.Count > 0)
            {
                NewFloorPlanSiteId = me.AllowedSiteIds[0];
            }

            await LoadCataloguesCoreAsync(preserveFloorPlanId: SelectedFloorPlan?.FloorPlanId);
            LastRefreshedLocalText = $"Updated {DateTimeOffset.Now:g}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReloadCataloguesAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await LoadCataloguesCoreAsync(preserveFloorPlanId: SelectedFloorPlan?.FloorPlanId);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadCataloguesCoreAsync(Guid? preserveFloorPlanId)
    {
        var siteFilter = string.IsNullOrWhiteSpace(SelectedSiteFilter) ||
                         string.Equals(SelectedSiteFilter, AllSitesOption, StringComparison.OrdinalIgnoreCase)
            ? null
            : SelectedSiteFilter.Trim();

        var locationsTask = _apiClient.GetLocationsAsync(siteFilter);
        var floorPlansTask = _apiClient.GetFloorPlansAsync(siteFilter);
        await Task.WhenAll(locationsTask, floorPlansTask);

        var locationsResult = locationsTask.Result;
        var floorPlansResult = floorPlansTask.Result;

        _allLocations.Clear();
        Locations.Clear();
        ParentLocationOptions.Clear();
        ParentLocationOptions.Add(new ParentLocationOptionViewModel(null, "(None — Root Site)"));

        var prevLocFilterId = SelectedLocationFilter?.LocationId;
        LocationFilterOptions.Clear();
        LocationFilterOptions.Add(new LocationFilterOption(null, "All Buildings / Floors / Rooms"));

        if (locationsResult.IsSuccess && locationsResult.Value is not null)
        {
            foreach (var loc in locationsResult.Value.OrderBy(l => l.SiteId).ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase))
            {
                _allLocations.Add(loc);
                Locations.Add(new LocationListItemViewModel(loc));
                ParentLocationOptions.Add(new ParentLocationOptionViewModel(loc.LocationId, $"{loc.Name} [{loc.Kind}] ({loc.SiteId})", loc));
                LocationFilterOptions.Add(new LocationFilterOption(loc.LocationId, $"{loc.Name} [{loc.Kind}]", loc.ParentLocationId));
                EnsureSiteFilterOption(loc.SiteId);
            }
        }

        SelectedParentLocation = ParentLocationOptions.FirstOrDefault();
        SelectedNewFloorPlanLocation = Locations.FirstOrDefault();

        _suppressSelectionReload = true;
        try
        {
            SelectedLocationFilter = LocationFilterOptions.FirstOrDefault(l => l.LocationId == prevLocFilterId)
                ?? LocationFilterOptions.FirstOrDefault();

            _allFloorPlans.Clear();
            FloorPlans.Clear();
            if (!floorPlansResult.IsSuccess || floorPlansResult.Value is null)
            {
                SelectedFloorPlan = null;
                ClearFloorPlanDetail();
                EmptyFloorPlansVisibility = Visibility.Visible;
                SetFeedback(
                    floorPlansResult.ErrorKind == ApiErrorKind.Forbidden ? InfoBarSeverity.Error : InfoBarSeverity.Warning,
                    "Unable to Load Floor Plans",
                    floorPlansResult.ErrorMessage ?? "Failed to retrieve floor plans from Hive server.");
                return;
            }

            foreach (var fp in floorPlansResult.Value.OrderBy(f => f.Title, StringComparer.OrdinalIgnoreCase))
            {
                _allFloorPlans.Add(fp);
                EnsureSiteFilterOption(fp.SiteId);
            }

            ApplyFloorPlanLocationFilter(preserveFloorPlanId, reloadDetail: false);
        }
        finally
        {
            _suppressSelectionReload = false;
        }

        await LoadFloorPlanDetailCoreAsync(SelectedFloorPlan?.FloorPlanId);
    }

    private void ApplyFloorPlanLocationFilter(Guid? preserveFloorPlanId = null, bool reloadDetail = true)
    {
        var prevSelected = preserveFloorPlanId ?? SelectedFloorPlan?.FloorPlanId;
        var filterLocId = SelectedLocationFilter?.LocationId;
        HashSet<Guid>? allowedLocationIds = null;

        if (filterLocId is { } rootId && rootId != Guid.Empty)
        {
            allowedLocationIds = [rootId];
            var added = true;
            while (added)
            {
                added = false;
                foreach (var loc in _allLocations)
                {
                    if (loc.ParentLocationId is { } parent &&
                        allowedLocationIds.Contains(parent) &&
                        allowedLocationIds.Add(loc.LocationId))
                    {
                        added = true;
                    }
                }
            }
        }

        FloorPlans.Clear();
        FloorPlanListItemViewModel? restored = null;
        var previousSuppress = _suppressSelectionReload;
        _suppressSelectionReload = true;
        try
        {
            foreach (var fp in _allFloorPlans)
            {
                if (allowedLocationIds is not null && !allowedLocationIds.Contains(fp.LocationId))
                {
                    continue;
                }

                var item = new FloorPlanListItemViewModel(fp);
                FloorPlans.Add(item);
                if (prevSelected == fp.FloorPlanId)
                {
                    restored = item;
                }
            }

            EmptyFloorPlansVisibility = FloorPlans.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SelectedFloorPlan = restored ?? FloorPlans.FirstOrDefault();
        }
        finally
        {
            _suppressSelectionReload = previousSuppress;
        }

        if (reloadDetail)
        {
            _ = LoadSelectedFloorPlanDetailAsync(SelectedFloorPlan?.FloorPlanId);
        }
    }

    private async Task RefreshPlacementOverlaysAsync()
    {
        var showRes = ShowResourcesOverlay;
        var showOps = ShowOperationsOverlay && CanViewOperationsOverlay;

        if (!showRes && !showOps)
        {
            foreach (var p in Placements)
            {
                p.ShowResourcesOverlayOnMarker = false;
                p.ShowOperationsOverlayOnMarker = false;
            }
            return;
        }

        Dictionary<Guid, string>? resourceByDevice = null;
        if (showRes)
        {
            var devRes = _mainViewModel.HasSupervisorScope
                ? await _apiClient.GetWorkstationsAsync()
                : await _apiClient.GetMyWorkstationsAsync();
            if (devRes.IsSuccess && devRes.Value is not null)
            {
                resourceByDevice = new Dictionary<Guid, string>();
                foreach (var d in devRes.Value)
                {
                    var cpu = d.CpuPercent is { } c ? $"CPU {c:F0}%" : "CPU —";
                    var ram = d.MemoryUsedPercent is { } m ? $"RAM {m:F0}%" : "RAM —";
                    var disk = d.FullestVolumeUsedPercent is { } v ? $"Disk {v:F0}%" : "Disk —";
                    resourceByDevice[d.DeviceId] = $"{cpu} · {ram} · {disk}";
                }
            }
        }

        Dictionary<Guid, string>? opsByDevice = null;
        if (showOps)
        {
            var opsRes = await _apiClient.GetActiveForensicOperationsAsync();
            if (opsRes.IsSuccess && opsRes.Value is not null)
            {
                opsByDevice = opsRes.Value
                    .GroupBy(o => o.DeviceId)
                    .ToDictionary(
                        g => g.Key,
                        g =>
                        {
                            var first = g.First();
                            return g.Count() > 1
                                ? $"Op: {first.ProductName} (+{g.Count() - 1})"
                                : $"Op: {first.ProductName} ({first.Status})";
                        });
            }
        }

        foreach (var p in Placements)
        {
            if (p.LinkedDeviceId is { } did)
            {
                if (resourceByDevice is not null && resourceByDevice.TryGetValue(did, out var resText))
                {
                    p.ResourcesOverlayText = resText;
                }
                else
                {
                    p.ResourcesOverlayText = string.Empty;
                }

                if (opsByDevice is not null && opsByDevice.TryGetValue(did, out var opText))
                {
                    p.OperationsOverlayText = opText;
                }
                else
                {
                    p.OperationsOverlayText = string.Empty;
                }
            }
            else
            {
                p.ResourcesOverlayText = string.Empty;
                p.OperationsOverlayText = string.Empty;
            }

            p.ShowResourcesOverlayOnMarker = showRes;
            p.ShowOperationsOverlayOnMarker = showOps;
        }
    }

    private async Task LoadSelectedFloorPlanDetailAsync(Guid? floorPlanId)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await LoadFloorPlanDetailCoreAsync(floorPlanId);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadFloorPlanDetailCoreAsync(Guid? floorPlanId)
    {
        if (floorPlanId is null || floorPlanId == Guid.Empty)
        {
            ClearFloorPlanDetail();
            return;
        }

        var detailResult = await _apiClient.GetFloorPlanDetailAsync(floorPlanId.Value);
        if (!detailResult.IsSuccess || detailResult.Value is null)
        {
            ClearFloorPlanDetail();
            SetFeedback(
                detailResult.ErrorKind == ApiErrorKind.Forbidden ? InfoBarSeverity.Error : InfoBarSeverity.Warning,
                "Unable to Load Floor Plan",
                detailResult.ErrorMessage ?? "Failed to load floor plan detail.");
            return;
        }

        await ApplyFloorPlanDetailAsync(detailResult.Value, fetchBackgroundIfPresent: true);
    }

    private async Task ApplyFloorPlanDetailAsync(FloorPlanDetailDto detail, bool fetchBackgroundIfPresent)
    {
        var previousPlacementId = SelectedPlacement?.PlacementId;
        CurrentFloorPlanDetail = detail;
        var summary = detail.Summary;

        CanvasWidth = Math.Clamp(summary.CanvasWidth, 200, 8192);
        CanvasHeight = Math.Clamp(summary.CanvasHeight, 200, 8192);
        GridSize = Math.Clamp(summary.GridSize, 4, 256);

        FloorPlanHeaderText = $"{summary.Title} ({summary.LocationName} · {summary.SiteId})";
        FloorPlanMetaText =
            $"Revision {summary.CurrentRevisionNumber} · RowVersion v{summary.RowVersion} · Canvas {summary.CanvasWidth}x{summary.CanvasHeight}px (Grid {summary.GridSize}px) · Updated {summary.UpdatedAtUtc.ToLocalTime():g}";

        UpdateSiteEditCapability(summary.SiteId);

        Placements.Clear();
        PlacementItemViewModel? restoredPlacement = null;
        foreach (var placement in detail.Placements)
        {
            var item = new PlacementItemViewModel(placement);
            Placements.Add(item);
            if (previousPlacementId == item.PlacementId)
            {
                restoredPlacement = item;
            }
        }

        EmptyPlacementsVisibility = Placements.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedPlacement = restoredPlacement ?? Placements.FirstOrDefault();

        UnplacedAssets.Clear();
        foreach (var asset in detail.UnplacedAssets.OrderBy(a => a.AssetNumber, StringComparer.OrdinalIgnoreCase))
        {
            UnplacedAssets.Add(new UnplacedAssetItemViewModel(asset));
        }

        SelectedUnplacedAsset = UnplacedAssets.FirstOrDefault();

        Revisions.Clear();
        foreach (var rev in detail.Revisions.OrderByDescending(r => r.RevisionNumber))
        {
            Revisions.Add(new RevisionItemViewModel(rev));
        }

        SelectedRevision = Revisions.FirstOrDefault();
        HasUnsavedChanges = false;
        HasLayoutConflict = false;
        LayoutChangeSummary = string.Empty;

        await RefreshPlacementOverlaysAsync();

        if (!summary.HasBackgroundImage)
        {
            BackgroundImageBytes = null;
            BackgroundStatusText = "No background image uploaded (grid canvas active)";
            return;
        }

        BackgroundStatusText = summary.BackgroundWidthPx is { } w && summary.BackgroundHeightPx is { } h
            ? $"Background: {summary.BackgroundContentType ?? "image"} ({w}x{h}px)"
            : $"Background: {summary.BackgroundContentType ?? "image"}";

        if (fetchBackgroundIfPresent)
        {
            var bgResult = await _apiClient.GetFloorPlanBackgroundBytesAsync(summary.FloorPlanId);
            if (bgResult.IsSuccess && bgResult.Value is { Length: > 0 } bytes)
            {
                BackgroundImageBytes = bytes;
            }
            else
            {
                BackgroundImageBytes = null;
                BackgroundStatusText = "Background image unavailable (failed to fetch bytes)";
            }
        }
    }

    private void ClearFloorPlanDetail()
    {
        CurrentFloorPlanDetail = null;
        Placements.Clear();
        UnplacedAssets.Clear();
        Revisions.Clear();
        SelectedPlacement = null;
        SelectedUnplacedAsset = null;
        SelectedRevision = null;
        BackgroundImageBytes = null;
        EmptyPlacementsVisibility = Visibility.Visible;
        HasUnsavedChanges = false;
        FloorPlanHeaderText = "No floor plan selected";
        FloorPlanMetaText = "Select or create a floor plan to inspect and edit asset placements.";
        BackgroundStatusText = "No background image uploaded";
    }

    [RelayCommand(CanExecute = nameof(CanExecuteEditorAction))]
    private async Task CreateLocationAsync()
    {
        if (!CanEditLaboratoryMap)
        {
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", "Supervisor or Administrator permissions are required to create locations.");
            return;
        }

        var siteId = NewLocationSiteId.Trim();
        var name = NewLocationName.Trim();
        var code = NewLocationCode.Trim();
        if (string.IsNullOrWhiteSpace(siteId) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(code))
        {
            SetFeedback(InfoBarSeverity.Warning, "Validation Required", "Site ID, Location Name, and Code are required.");
            return;
        }

        if (!LocationHierarchyValidator.TryParseKind(NewLocationKind, out var kind))
        {
            SetFeedback(InfoBarSeverity.Warning, "Invalid Location Kind", $"Unsupported location kind '{NewLocationKind}'.");
            return;
        }

        LocationKind? parentKind = null;
        if (SelectedParentLocation?.Dto is { } parentDto &&
            LocationHierarchyValidator.TryParseKind(parentDto.Kind, out var parsedParentKind))
        {
            parentKind = parsedParentKind;
        }

        if (!LocationHierarchyValidator.IsValidParent(kind, parentKind, out var hierarchyError))
        {
            SetFeedback(InfoBarSeverity.Warning, "Invalid Location Hierarchy", hierarchyError ?? "Invalid parent location.");
            return;
        }

        IsBusy = true;
        try
        {
            var request = new CreateLocationRequest(
                SiteId: siteId,
                Kind: kind.ToString(),
                ParentLocationId: SelectedParentLocation?.LocationId,
                Name: name,
                Code: code,
                Description: string.IsNullOrWhiteSpace(NewLocationDescription) ? null : NewLocationDescription.Trim());

            var result = await _apiClient.CreateLocationAsync(request);
            if (!result.IsSuccess || result.Value is null)
            {
                SetFeedback(InfoBarSeverity.Error, "Create Location Failed", result.ErrorMessage ?? "Unable to create laboratory location.");
                return;
            }

            NewLocationName = string.Empty;
            NewLocationCode = string.Empty;
            NewLocationDescription = string.Empty;

            await LoadCataloguesCoreAsync(preserveFloorPlanId: SelectedFloorPlan?.FloorPlanId);
            SetFeedback(InfoBarSeverity.Success, "Location Created", $"Created {result.Value.Kind} '{result.Value.Name}' ({result.Value.Code}) in {result.Value.SiteId}.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteEditorAction))]
    private async Task CreateFloorPlanAsync()
    {
        if (!CanEditLaboratoryMap)
        {
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", "Supervisor or Administrator permissions are required to create floor plans.");
            return;
        }

        if (SelectedNewFloorPlanLocation is null)
        {
            SetFeedback(InfoBarSeverity.Warning, "Location Required", "Create and select a laboratory location before creating a floor plan.");
            return;
        }

        var siteId = string.IsNullOrWhiteSpace(NewFloorPlanSiteId)
            ? SelectedNewFloorPlanLocation.Dto.SiteId
            : NewFloorPlanSiteId.Trim();
        var title = NewFloorPlanTitle.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            SetFeedback(InfoBarSeverity.Warning, "Title Required", "Enter a floor plan title.");
            return;
        }

        if (!int.TryParse(NewFloorPlanWidthText, out var width) || width < 200 || width > 8192 ||
            !int.TryParse(NewFloorPlanHeightText, out var height) || height < 200 || height > 8192 ||
            !int.TryParse(NewFloorPlanGridSizeText, out var gridSize) || gridSize < 4 || gridSize > 256)
        {
            SetFeedback(InfoBarSeverity.Warning, "Invalid Canvas Dimensions", "Canvas width/height must be 200..8192 px and grid size 4..256 px.");
            return;
        }

        IsBusy = true;
        try
        {
            var request = new CreateFloorPlanRequest(
                SiteId: siteId,
                LocationId: SelectedNewFloorPlanLocation.LocationId,
                Title: title,
                CanvasWidth: width,
                CanvasHeight: height,
                GridSize: gridSize);

            var result = await _apiClient.CreateFloorPlanAsync(request);
            if (!result.IsSuccess || result.Value is null)
            {
                SetFeedback(InfoBarSeverity.Error, "Create Floor Plan Failed", result.ErrorMessage ?? "Unable to create floor plan.");
                return;
            }

            NewFloorPlanTitle = string.Empty;
            await LoadCataloguesCoreAsync(preserveFloorPlanId: result.Value.FloorPlanId);
            SetFeedback(InfoBarSeverity.Success, "Floor Plan Created", $"Created floor plan '{result.Value.Title}' ({result.Value.SiteId}).");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ZoomIn() => Zoom = LaboratoryMapGeometry.ClampZoom(Zoom + 0.25);

    [RelayCommand]
    private void ZoomOut() => Zoom = LaboratoryMapGeometry.ClampZoom(Zoom - 0.25);

    [RelayCommand]
    private void ResetZoom() => Zoom = 1.0;

    [RelayCommand(CanExecute = nameof(CanExecutePlaceAsset))]
    private void PlaceSelectedAsset()
    {
        if (CurrentFloorPlanDetail is null || SelectedUnplacedAsset is null || !CanEditLaboratoryMap)
        {
            return;
        }

        var unplaced = SelectedUnplacedAsset;
        var offsetIndex = Placements.Count % 6;
        var initialX = Math.Clamp(0.45 + (offsetIndex * 0.03), 0.05, 0.95);
        var initialY = Math.Clamp(0.45 + (offsetIndex * 0.03), 0.05, 0.95);
        if (IsSnapToGridEnabled)
        {
            (initialX, initialY) = LaboratoryMapGeometry.SnapToGrid(initialX, initialY, CanvasWidth, CanvasHeight, GridSize);
        }

        var placement = new PlacementItemViewModel(
            unplaced.Dto,
            CurrentFloorPlanDetail.Summary.FloorPlanId,
            CurrentFloorPlanDetail.Summary.CurrentRevisionNumber,
            initialX,
            initialY,
            isAlias: false);

        Placements.Add(placement);
        UnplacedAssets.Remove(unplaced);
        SelectedUnplacedAsset = UnplacedAssets.FirstOrDefault();
        EmptyPlacementsVisibility = Placements.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedPlacement = placement;
        HasUnsavedChanges = true;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteSelectedMarkerAction))]
    private void AddAliasPlacement()
    {
        if (CurrentFloorPlanDetail is null || SelectedPlacement is null || !CanEditLaboratoryMap)
        {
            return;
        }

        var source = SelectedPlacement;
        var (nx, ny) = LaboratoryMapGeometry.NudgeNormalized(
            source.NormalizedX,
            source.NormalizedY,
            deltaXSteps: 2,
            deltaYSteps: 2,
            CanvasWidth,
            CanvasHeight,
            GridSize,
            snapToGrid: IsSnapToGridEnabled);

        var aliasDto = new AssetPlacementOverlayDto(
            PlacementId: Guid.NewGuid(),
            FloorPlanId: source.FloorPlanId,
            RevisionNumber: source.RevisionNumber,
            AssetId: source.AssetId,
            AssetNumber: source.AssetNumber,
            AssetCategory: source.AssetCategory,
            AssetStatus: source.AssetStatus,
            AssetCondition: source.AssetCondition,
            AllocatedUserSid: source.AllocatedUserSid,
            LinkedDeviceId: source.LinkedDeviceId,
            PlacementLabel: string.IsNullOrWhiteSpace(source.PlacementLabel) ? "Alias" : $"{source.PlacementLabel} (Alias)",
            NormalizedX: nx,
            NormalizedY: ny,
            RotationDegrees: source.RotationDegrees,
            IsAlias: true,
            ConnectivityState: source.ConnectivityState,
            ProtectionState: source.ProtectionState,
            HealthSeverity: source.HealthSeverity,
            ComplianceStatus: source.ComplianceStatus,
            IsStale: source.IsStale,
            LastSeenAtUtc: source.LastSeenAtUtc);

        var aliasVm = new PlacementItemViewModel(aliasDto);
        Placements.Add(aliasVm);
        EmptyPlacementsVisibility = Visibility.Collapsed;
        SelectedPlacement = aliasVm;
        HasUnsavedChanges = true;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteSelectedMarkerAction))]
    private void RemoveSelectedPlacement()
    {
        if (SelectedPlacement is null || !CanEditLaboratoryMap)
        {
            return;
        }

        var target = SelectedPlacement;
        Placements.Remove(target);
        EmptyPlacementsVisibility = Placements.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // If no remaining primary/alias markers reference this asset, return it to the unplaced queue.
        if (!Placements.Any(p => p.AssetId == target.AssetId) &&
            !UnplacedAssets.Any(u => u.AssetId == target.AssetId))
        {
            var summary = new AssetSummaryDto(
                AssetId: target.AssetId,
                AssetNumber: target.AssetNumber,
                Category: target.AssetCategory,
                SiteId: CurrentFloorPlanDetail?.Summary.SiteId ?? string.Empty,
                Status: target.AssetStatus,
                Condition: target.AssetCondition,
                Manufacturer: null,
                Model: null,
                SerialNumber: null,
                SerialProvenance: "Manual",
                LocationLabel: target.PlacementLabel,
                LinkedDeviceId: target.LinkedDeviceId,
                AllocatedUserSid: target.AllocatedUserSid,
                QrLabelRevoked: false,
                RowVersion: 1,
                UpdatedAtUtc: DateTimeOffset.UtcNow);
            UnplacedAssets.Add(new UnplacedAssetItemViewModel(summary));
            SelectedUnplacedAsset ??= UnplacedAssets.FirstOrDefault();
        }

        SelectedPlacement = Placements.FirstOrDefault();
        HasUnsavedChanges = true;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteSelectedMarkerAction))]
    private void NudgeLeft() => NudgeSelectedByDirection(-1, 0, coarse: false);

    [RelayCommand(CanExecute = nameof(CanExecuteSelectedMarkerAction))]
    private void NudgeRight() => NudgeSelectedByDirection(1, 0, coarse: false);

    [RelayCommand(CanExecute = nameof(CanExecuteSelectedMarkerAction))]
    private void NudgeUp() => NudgeSelectedByDirection(0, -1, coarse: false);

    [RelayCommand(CanExecute = nameof(CanExecuteSelectedMarkerAction))]
    private void NudgeDown() => NudgeSelectedByDirection(0, 1, coarse: false);

    public void NudgeSelectedByDirection(int dirX, int dirY, bool coarse)
    {
        if (!CanExecuteSelectedMarkerAction() || SelectedPlacement is null)
        {
            return;
        }

        var multiplier = coarse ? 3 : 1;
        var (nx, ny) = LaboratoryMapGeometry.NudgeNormalized(
            SelectedPlacement.NormalizedX,
            SelectedPlacement.NormalizedY,
            dirX * multiplier,
            dirY * multiplier,
            CanvasWidth,
            CanvasHeight,
            GridSize,
            snapToGrid: IsSnapToGridEnabled);

        SelectedPlacement.NormalizedX = nx;
        SelectedPlacement.NormalizedY = ny;
        SyncSelectedPlacementEditor(SelectedPlacement);
        HasUnsavedChanges = true;
    }

    public void MovePlacementToCanvasPosition(PlacementItemViewModel placement, double canvasX, double canvasY, bool applySnap)
    {
        if (!CanEditLaboratoryMap)
        {
            return;
        }

        var zoom = LaboratoryMapGeometry.ClampZoom(Zoom);
        var (normX, normY) = LaboratoryMapGeometry.CanvasToNormalized(canvasX / zoom, canvasY / zoom, CanvasWidth, CanvasHeight);

        if (applySnap && IsSnapToGridEnabled)
        {
            (normX, normY) = LaboratoryMapGeometry.SnapToGrid(normX, normY, CanvasWidth, CanvasHeight, GridSize);
        }

        placement.NormalizedX = normX;
        placement.NormalizedY = normY;
        if (ReferenceEquals(SelectedPlacement, placement))
        {
            SyncSelectedPlacementEditor(placement);
        }

        HasUnsavedChanges = true;
    }

    public void MarkLayoutDirty() => HasUnsavedChanges = true;

    [RelayCommand(CanExecute = nameof(CanExecuteSelectedMarkerAction))]
    private void ApplySelectedMarkerEdits()
    {
        if (SelectedPlacement is null || !CanEditLaboratoryMap)
        {
            return;
        }

        if (!double.TryParse(EditMarkerXText, out var x) ||
            !double.TryParse(EditMarkerYText, out var y) ||
            !double.TryParse(EditMarkerRotationText, out var rotation))
        {
            SetFeedback(InfoBarSeverity.Warning, "Invalid Coordinates", "Enter numeric values for X (0..1), Y (0..1), and Rotation (-360..360).");
            return;
        }

        var candidate = new AssetPlacementInputDto(
            SelectedPlacement.AssetId,
            string.IsNullOrWhiteSpace(EditMarkerLabel) ? null : EditMarkerLabel.Trim(),
            x,
            y,
            rotation,
            SelectedPlacement.IsAlias,
            SelectedPlacement.LinkedDeviceId);

        if (!PlacementCoordinateValidator.TryValidatePlacement(candidate, out var error))
        {
            SetFeedback(InfoBarSeverity.Warning, "Invalid Placement Values", error ?? "Marker coordinates are out of range.");
            return;
        }

        if (IsSnapToGridEnabled)
        {
            (x, y) = LaboratoryMapGeometry.SnapToGrid(x, y, CanvasWidth, CanvasHeight, GridSize);
        }

        SelectedPlacement.PlacementLabel = EditMarkerLabel.Trim();
        SelectedPlacement.NormalizedX = x;
        SelectedPlacement.NormalizedY = y;
        SelectedPlacement.RotationDegrees = rotation;
        SyncSelectedPlacementEditor(SelectedPlacement);
        HasUnsavedChanges = true;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteSaveLayout))]
    private async Task SaveLayoutAsync()
    {
        if (CurrentFloorPlanDetail is null || !CanEditLaboratoryMap)
        {
            return;
        }

        var placementInputs = Placements.Select(p => p.ToInputDto()).ToList();
        if (!PlacementCoordinateValidator.TryValidateBatch(placementInputs, out var validationError))
        {
            SetFeedback(InfoBarSeverity.Warning, "Invalid Floor Plan Layout", validationError ?? "One or more placements failed validation.");
            return;
        }

        IsBusy = true;
        try
        {
            var request = new SaveFloorPlanLayoutRequest(
                ChangeSummary: string.IsNullOrWhiteSpace(LayoutChangeSummary) ? null : LayoutChangeSummary.Trim(),
                ExpectedRowVersion: CurrentFloorPlanDetail.Summary.RowVersion,
                Placements: placementInputs);

            var result = await _apiClient.SaveFloorPlanLayoutAsync(CurrentFloorPlanDetail.Summary.FloorPlanId, request);
            if (!result.IsSuccess || result.Value is null)
            {
                if (result.ErrorKind == ApiErrorKind.Conflict)
                {
                    HasLayoutConflict = true;
                }

                var title = result.ErrorKind == ApiErrorKind.Conflict
                    ? "Concurrency Conflict (409)"
                    : "Save Layout Failed";
                SetFeedback(
                    InfoBarSeverity.Error,
                    title,
                    result.ErrorMessage ?? "Unable to save floor plan layout. Refresh and retry.");
                return;
            }

            IsEditMode = false;
            HasLayoutConflict = false;
            await ApplyFloorPlanDetailAsync(result.Value, fetchBackgroundIfPresent: false);
            UpdateFloorPlanSummaryInList(result.Value.Summary);
            SetFeedback(
                InfoBarSeverity.Success,
                "Layout Saved",
                $"Saved revision {result.Value.Summary.CurrentRevisionNumber} ({result.Value.Placements.Count} placements, RowVersion v{result.Value.Summary.RowVersion}).");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteRevertRevision))]
    private async Task RevertRevisionAsync()
    {
        if (CurrentFloorPlanDetail is null || SelectedRevision is null || !CanEditLaboratoryMap)
        {
            return;
        }

        var reason = RevertReason.Trim();
        if (string.IsNullOrWhiteSpace(reason))
        {
            SetFeedback(InfoBarSeverity.Warning, "Reason Required", "Enter a mandatory operational reason before reverting a revision.");
            return;
        }

        IsBusy = true;
        try
        {
            var request = new RevertFloorPlanRevisionRequest(
                TargetRevisionNumber: SelectedRevision.RevisionNumber,
                Reason: reason,
                ExpectedRowVersion: CurrentFloorPlanDetail.Summary.RowVersion);

            var result = await _apiClient.RevertFloorPlanRevisionAsync(CurrentFloorPlanDetail.Summary.FloorPlanId, request);
            if (!result.IsSuccess || result.Value is null)
            {
                var title = result.ErrorKind == ApiErrorKind.Conflict
                    ? "Concurrency Conflict (409)"
                    : "Revert Revision Failed";
                SetFeedback(InfoBarSeverity.Error, title, result.ErrorMessage ?? "Unable to revert floor plan revision.");
                return;
            }

            RevertReason = string.Empty;
            await ApplyFloorPlanDetailAsync(result.Value, fetchBackgroundIfPresent: false);
            UpdateFloorPlanSummaryInList(result.Value.Summary);
            SetFeedback(
                InfoBarSeverity.Success,
                "Revision Reverted",
                $"Created new revision {result.Value.Summary.CurrentRevisionNumber} from revision {request.TargetRevisionNumber}.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task UploadBackgroundAsync(string fileName, byte[] payload, string contentType)
    {
        if (CurrentFloorPlanDetail is null || !CanEditLaboratoryMap)
        {
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", "Supervisor or Administrator permissions are required to upload floor plan backgrounds.");
            return;
        }

        var validation = FloorPlanImageValidator.Validate(contentType, payload);
        if (!validation.IsValid)
        {
            SetFeedback(InfoBarSeverity.Error, "Invalid Floor Plan Image", validation.RejectionReason ?? "Only valid PNG or JPEG images up to 5 MiB and 8192px are permitted.");
            return;
        }

        IsBusy = true;
        try
        {
            var floorPlanId = CurrentFloorPlanDetail.Summary.FloorPlanId;
            var result = await _apiClient.UploadFloorPlanBackgroundAsync(
                floorPlanId,
                fileName,
                payload,
                validation.NormalizedContentType);

            if (!result.IsSuccess || result.Value is null)
            {
                SetFeedback(InfoBarSeverity.Error, "Background Upload Failed", result.ErrorMessage ?? "Unable to upload floor plan background image.");
                return;
            }

            UpdateFloorPlanSummaryInList(result.Value);
            await LoadFloorPlanDetailCoreAsync(floorPlanId);
            SetFeedback(
                InfoBarSeverity.Success,
                "Background Uploaded",
                $"Uploaded {validation.NormalizedContentType} ({validation.WidthPx}x{validation.HeightPx}px) for '{result.Value.Title}'.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ReportUiError(string title, string message) =>
        SetFeedback(InfoBarSeverity.Error, title, message);

    [RelayCommand(CanExecute = nameof(CanNavigateToWorkstation))]
    private void NavigateToWorkstation()
    {
        if (SelectedPlacement?.LinkedDeviceId is not { } deviceId || deviceId == Guid.Empty)
        {
            return;
        }

        App.MainWindowInstance?.NavigateToWorkstationDetail(deviceId);
    }

    [RelayCommand(CanExecute = nameof(CanNavigateToAssets))]
    private void NavigateToAssets()
    {
        if (SelectedPlacement is null)
        {
            return;
        }

        var targetAssetId = SelectedPlacement.AssetId;
        App.MainWindowInstance?.NavigateTo(MainViewModel.PageKeys.Assets);
        var match = App.AssetsViewModel.Assets.FirstOrDefault(a => a.AssetId == targetAssetId);
        if (match is not null)
        {
            App.AssetsViewModel.SelectedAsset = match;
        }
    }

    private bool CanExecuteEditorAction() => !IsBusy && CanEditLaboratoryMap;
    private bool CanExecutePlaceAsset() => !IsBusy && IsEditingActive && CurrentFloorPlanDetail is not null && SelectedUnplacedAsset is not null;
    private bool CanExecuteSelectedMarkerAction() => !IsBusy && IsEditingActive && CurrentFloorPlanDetail is not null && SelectedPlacement is not null;
    private bool CanExecuteSaveLayout() => !IsBusy && IsEditingActive && CurrentFloorPlanDetail is not null;
    private bool CanExecuteRevertRevision() => !IsBusy && CanEditLaboratoryMap && CurrentFloorPlanDetail is not null && SelectedRevision is not null;
    private bool CanNavigateToWorkstation() =>
        SelectedPlacement?.HasLinkedDevice == true &&
        _mainViewModel.CanNavigateTo(MainViewModel.PageKeys.Workstations) &&
        _mainViewModel.CanNavigateTo(MainViewModel.PageKeys.WorkstationDetail);
    private bool CanNavigateToAssets() =>
        SelectedPlacement is not null &&
        _mainViewModel.CanNavigateTo(MainViewModel.PageKeys.Assets);

    private void SyncSelectedPlacementEditor(PlacementItemViewModel? placement)
    {
        if (placement is null)
        {
            SelectedMarkerHeaderText = "No marker selected";
            SelectedMarkerDetailText = "Select a marker on the floor plan canvas or in the accessible list.";
            EditMarkerLabel = string.Empty;
            EditMarkerXText = "0.500";
            EditMarkerYText = "0.500";
            EditMarkerRotationText = "0";
            return;
        }

        SelectedMarkerHeaderText = placement.DisplayTitle;
        SelectedMarkerDetailText = $"{placement.LiveStateSummaryText} · {placement.StaleBadgeText} · {placement.LinkedDeviceText}";
        EditMarkerLabel = placement.PlacementLabel;
        EditMarkerXText = placement.NormalizedX.ToString("0.000");
        EditMarkerYText = placement.NormalizedY.ToString("0.000");
        EditMarkerRotationText = placement.RotationDegrees.ToString("0.#");
    }

    private void UpdateFloorPlanSummaryInList(FloorPlanSummaryDto updated)
    {
        var idx = -1;
        for (var i = 0; i < FloorPlans.Count; i++)
        {
            if (FloorPlans[i].FloorPlanId == updated.FloorPlanId)
            {
                idx = i;
                break;
            }
        }

        if (idx < 0)
        {
            return;
        }

        _suppressSelectionReload = true;
        try
        {
            var replacement = new FloorPlanListItemViewModel(updated);
            FloorPlans[idx] = replacement;
            if (SelectedFloorPlan?.FloorPlanId == updated.FloorPlanId)
            {
                SelectedFloorPlan = replacement;
            }
        }
        finally
        {
            _suppressSelectionReload = false;
        }
    }

    private void PopulateSiteFilters(MeResponse me)
    {
        var current = SelectedSiteFilter;
        SiteFilterOptions.Clear();
        SiteFilterOptions.Add(AllSitesOption);
        foreach (var siteId in me.AllowedSiteIds.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
        {
            EnsureSiteFilterOption(siteId);
        }

        SelectedSiteFilter = SiteFilterOptions.Contains(current) ? current : AllSitesOption;
    }

    private void EnsureSiteFilterOption(string siteId)
    {
        if (string.IsNullOrWhiteSpace(siteId))
        {
            return;
        }

        if (!SiteFilterOptions.Any(s => string.Equals(s, siteId, StringComparison.OrdinalIgnoreCase)))
        {
            SiteFilterOptions.Add(siteId);
        }
    }

    private void UpdateCapabilities(ActorIdentity actor)
    {
        var canEditAnySite = !actor.IsDevice &&
                             actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor) &&
                             (actor.AllSitesAccess || actor.AllowedSiteIds.Count > 0);
        CanEditLaboratoryMap = canEditAnySite;
        if (!canEditAnySite)
        {
            IsEditMode = false;
        }
        CanViewOperationsOverlay = !actor.IsDevice && actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor, HiveRole.Auditor);
        OperationsOverlayToggleVisibility = CanViewOperationsOverlay ? Visibility.Visible : Visibility.Collapsed;
        EditorControlsVisibility = canEditAnySite ? Visibility.Visible : Visibility.Collapsed;
        ReadOnlyNoticeVisibility = canEditAnySite ? Visibility.Collapsed : Visibility.Visible;

        var rolesDisplay = actor.Roles.Count > 0
            ? string.Join(", ", actor.Roles.Select(r => r.ToString()))
            : "None";

        RoleScopeSummaryText = canEditAnySite
            ? $"Map Editor (View-Only Default · Supervisor/Administrator) · Roles: {rolesDisplay}"
            : $"Read-Only Laboratory Map View · Roles: {rolesDisplay}";
    }

    private void UpdateSiteEditCapability(string siteId)
    {
        if (_currentActor is null)
        {
            return;
        }

        var canEditSite = ScopeAuthorizationService.CanEditLaboratoryMap(_currentActor, siteId);
        CanEditLaboratoryMap = canEditSite;
        if (!canEditSite)
        {
            IsEditMode = false;
        }
        EditorControlsVisibility = canEditSite ? Visibility.Visible : Visibility.Collapsed;
        ReadOnlyNoticeVisibility = canEditSite ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyUnauthenticatedState()
    {
        _currentActor = null;
        CanEditLaboratoryMap = false;
        IsEditMode = false;
        HasLayoutConflict = false;
        CanViewOperationsOverlay = false;
        OperationsOverlayToggleVisibility = Visibility.Collapsed;
        EditorControlsVisibility = Visibility.Collapsed;
        ReadOnlyNoticeVisibility = Visibility.Visible;
        RoleScopeSummaryText = "Not signed in";
        _allFloorPlans.Clear();
        _allLocations.Clear();
        LocationFilterOptions.Clear();
        FloorPlans.Clear();
        Locations.Clear();
        ClearFloorPlanDetail();
        EmptyFloorPlansVisibility = Visibility.Visible;
    }

    private async Task<MeResponse?> ResolveCurrentUserAsync()
    {
        if (_mainViewModel.CurrentUser is { } cached)
        {
            return cached;
        }

        var meResult = await _apiClient.GetMeAsync();
        if (meResult.IsSuccess && meResult.Value is not null)
        {
            return meResult.Value;
        }

        var severity = meResult.ErrorKind is ApiErrorKind.Unauthorized or ApiErrorKind.Forbidden
            ? InfoBarSeverity.Error
            : InfoBarSeverity.Warning;
        SetFeedback(
            severity,
            "Authentication Required",
            meResult.ErrorMessage ?? "Sign in to load laboratory floor plans.");
        return null;
    }

    private void SetFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackSeverity = severity;
        FeedbackTitle = title;
        FeedbackMessage = message;
        IsFeedbackOpen = true;
    }

    private static ActorIdentity ToActorIdentity(MeResponse me)
    {
        var roles = new HashSet<HiveRole>();
        foreach (var raw in me.Roles)
        {
            if (Enum.TryParse<HiveRole>(raw, ignoreCase: true, out var parsed))
            {
                roles.Add(parsed);
            }
        }

        var sites = new HashSet<string>(me.AllowedSiteIds, StringComparer.OrdinalIgnoreCase);
        return new ActorIdentity(
            me.UserSid,
            me.DisplayName,
            roles,
            sites,
            me.AllSitesAccess,
            IsDevice: false,
            DeviceId: null);
    }
}
