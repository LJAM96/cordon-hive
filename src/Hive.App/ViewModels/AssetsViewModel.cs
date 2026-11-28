using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Assets;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public sealed class AssetItemViewModel
{
    public AssetItemViewModel(AssetSummaryDto dto, bool canViewSerialNumbers)
    {
        Dto = dto;
        AssetId = dto.AssetId;
        AssetNumber = dto.AssetNumber;
        Category = dto.Category;
        Status = dto.Status;
        Condition = dto.Condition;
        SiteId = dto.SiteId;
        LocationLabel = string.IsNullOrWhiteSpace(dto.LocationLabel) ? "Unassigned" : dto.LocationLabel;
        SerialNumber = canViewSerialNumbers
            ? (string.IsNullOrWhiteSpace(dto.SerialNumber) ? "—" : dto.SerialNumber)
            : "[REDACTED]";
        AllocatedUserSid = string.IsNullOrWhiteSpace(dto.AllocatedUserSid) ? "Unallocated" : dto.AllocatedUserSid;
        RowVersion = dto.RowVersion;
        RowVersionDisplay = $"v{dto.RowVersion}";
        HardwareSummary = BuildHardwareSummary(dto.Manufacturer, dto.Model);
        QrStatusText = dto.QrLabelRevoked ? "QR Revoked" : "QR Active";
        StatusAccessibilityName =
            $"{AssetNumber}, {Category}, Status {Status}, Condition {Condition}, Site {SiteId}, Location {LocationLabel}, Serial {SerialNumber}, Allocated {AllocatedUserSid}, RowVersion {RowVersion}";
    }

    public AssetSummaryDto Dto { get; }
    public Guid AssetId { get; }
    public string AssetNumber { get; }
    public string Category { get; }
    public string Status { get; }
    public string Condition { get; }
    public string SiteId { get; }
    public string LocationLabel { get; }
    public string SerialNumber { get; }
    public string AllocatedUserSid { get; }
    public long RowVersion { get; }
    public string RowVersionDisplay { get; }
    public string HardwareSummary { get; }
    public string QrStatusText { get; }
    public string StatusAccessibilityName { get; }

    private static string BuildHardwareSummary(string? manufacturer, string? model)
    {
        var parts = new[] { manufacturer, model }.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        return parts.Length == 0 ? "Hardware model unspecified" : string.Join(" ", parts);
    }
}

public sealed partial class AssetsViewModel : ObservableObject
{
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;

    public string[] CategoryOptions { get; } =
    [
        nameof(AssetCategory.Workstation),
        nameof(AssetCategory.Monitor),
        nameof(AssetCategory.LabStorage),
        nameof(AssetCategory.ForensicWriteBlocker),
        nameof(AssetCategory.LicenceDongle),
        nameof(AssetCategory.MobileExtractionEquipment),
        nameof(AssetCategory.AdapterCable),
        nameof(AssetCategory.SpareHardware)
    ];

    public string[] TransitionStatusOptions { get; } =
    [
        nameof(AssetStatus.Available),
        nameof(AssetStatus.Damaged),
        nameof(AssetStatus.Missing),
        nameof(AssetStatus.Repair),
        nameof(AssetStatus.Retired)
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyCanExecuteChangedFor(nameof(CreateAssetCommand))]
    [NotifyCanExecuteChangedFor(nameof(TransitionSelectedAssetCommand))]
    [NotifyCanExecuteChangedFor(nameof(InspectQrUriCommand))]
    public partial bool IsBusy { get; set; }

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
    [NotifyCanExecuteChangedFor(nameof(CreateAssetCommand))]
    [NotifyCanExecuteChangedFor(nameof(TransitionSelectedAssetCommand))]
    public partial bool CanManageAssets { get; set; }

    [ObservableProperty]
    public partial Visibility ManageAssetsVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility ReadOnlyAssetsNoticeVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility EmptyAssetsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TransitionSelectedAssetCommand))]
    [NotifyCanExecuteChangedFor(nameof(InspectQrUriCommand))]
    public partial AssetItemViewModel? SelectedAsset { get; set; }

    [ObservableProperty]
    public partial string SelectedAssetHeaderText { get; set; } = "No asset selected";

    [ObservableProperty]
    public partial string SelectedAssetDetailText { get; set; } = "Select an asset to inspect details, transition lifecycle status, or view its opaque QR URI.";

    // Registration form fields
    [ObservableProperty]
    public partial string NewAssetNumber { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedCategory { get; set; } = nameof(AssetCategory.Workstation);

    [ObservableProperty]
    public partial string NewSiteId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewManufacturer { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewModel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewSerialNumber { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewLocationLabel { get; set; } = string.Empty;

    // Lifecycle transition & QR inspection
    [ObservableProperty]
    public partial string SelectedTargetStatus { get; set; } = nameof(AssetStatus.Available);

    [ObservableProperty]
    public partial string TransitionReason { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string InspectedQrUri { get; set; } = "Not inspected";

    [ObservableProperty]
    public partial string InspectedQrDetailText { get; set; } = string.Empty;

    public bool IsNotBusy => !IsBusy;

    public ObservableCollection<AssetItemViewModel> Assets { get; } = [];

    public AssetsViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
    }

    partial void OnSelectedAssetChanged(AssetItemViewModel? value)
    {
        UpdateSelectedAssetSummary(value);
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

            var actor = ToActorIdentity(me);
            UpdateCapabilities(actor);

            if (string.IsNullOrWhiteSpace(NewSiteId) && me.AllowedSiteIds.Count > 0)
            {
                NewSiteId = me.AllowedSiteIds[0];
            }

            var result = await _apiClient.GetAssetsAsync();
            if (!result.IsSuccess || result.Value is null)
            {
                Assets.Clear();
                EmptyAssetsVisibility = Visibility.Visible;
                SelectedAsset = null;
                SetFeedback(
                    result.ErrorKind == ApiErrorKind.Forbidden ? InfoBarSeverity.Error : InfoBarSeverity.Warning,
                    "Unable to Load Assets",
                    result.ErrorMessage ?? "Failed to retrieve scoped assets from Hive server.");
                return;
            }

            var previousId = SelectedAsset?.AssetId;
            Assets.Clear();
            AssetItemViewModel? restored = null;

            foreach (var dto in result.Value.OrderBy(a => a.AssetNumber, StringComparer.OrdinalIgnoreCase))
            {
                var canViewSerials = ScopeAuthorizationService.CanViewAssetSerialNumbers(actor, dto.SiteId);
                var item = new AssetItemViewModel(dto, canViewSerials);
                Assets.Add(item);
                if (previousId == dto.AssetId)
                {
                    restored = item;
                }
            }

            EmptyAssetsVisibility = Assets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SelectedAsset = restored ?? Assets.FirstOrDefault();
            LastRefreshedLocalText = $"Updated {DateTimeOffset.Now:g}";

            if (IsFeedbackOpen && FeedbackSeverity == InfoBarSeverity.Warning)
            {
                IsFeedbackOpen = false;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExecuteCreateAsset))]
    private async Task CreateAssetAsync()
    {
        if (!CanManageAssets)
        {
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", "Only Supervisor or Administrator roles can register assets.");
            return;
        }

        if (string.IsNullOrWhiteSpace(NewAssetNumber) || string.IsNullOrWhiteSpace(NewSiteId))
        {
            SetFeedback(InfoBarSeverity.Warning, "Validation Required", "Asset Number and Site ID are required.");
            return;
        }

        var category = string.IsNullOrWhiteSpace(SelectedCategory)
            ? nameof(AssetCategory.Workstation)
            : SelectedCategory.Trim();

        if (AssetEvidenceExclusionValidator.IsExcludedAsExhibit(category, null, out _))
        {
            SetFeedback(
                InfoBarSeverity.Error,
                "Exhibit Registration Blocked",
                "Forensic exhibits and evidential media must never be registered in the lab asset catalogue.");
            return;
        }

        IsBusy = true;
        try
        {
            var request = new CreateAssetRequest(
                AssetNumber: NewAssetNumber.Trim(),
                Category: category,
                SiteId: NewSiteId.Trim(),
                Manufacturer: NullIfBlank(NewManufacturer),
                Model: NullIfBlank(NewModel),
                SerialNumber: NullIfBlank(NewSerialNumber),
                LocationLabel: NullIfBlank(NewLocationLabel));

            var result = await _apiClient.CreateAssetAsync(request);
            if (!result.IsSuccess || result.Value is null)
            {
                SetFeedback(
                    InfoBarSeverity.Error,
                    "Asset Registration Failed",
                    result.ErrorMessage ?? "Unable to register laboratory asset.");
                return;
            }

            var createdNumber = result.Value.AssetNumber;
            ClearRegistrationForm();
            await LoadAsync();

            SelectedAsset = Assets.FirstOrDefault(a => a.AssetId == result.Value.AssetId) ?? SelectedAsset;
            SetFeedback(
                InfoBarSeverity.Success,
                "Asset Registered",
                $"Registered laboratory asset '{createdNumber}' ({result.Value.Category}) at {result.Value.SiteId}.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanExecuteCreateAsset() => !IsBusy && CanManageAssets;

    [RelayCommand(CanExecute = nameof(CanExecuteTransitionAsset))]
    private async Task TransitionSelectedAssetAsync()
    {
        if (!CanManageAssets)
        {
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", "Only Supervisor or Administrator roles can transition asset status.");
            return;
        }

        if (SelectedAsset is null)
        {
            SetFeedback(InfoBarSeverity.Warning, "No Asset Selected", "Select an asset before transitioning its lifecycle status.");
            return;
        }

        if (string.IsNullOrWhiteSpace(TransitionReason))
        {
            SetFeedback(InfoBarSeverity.Warning, "Reason Required", "Enter a mandatory operational reason before transitioning asset status.");
            return;
        }

        var targetAsset = SelectedAsset;
        var targetStatus = string.IsNullOrWhiteSpace(SelectedTargetStatus)
            ? nameof(AssetStatus.Available)
            : SelectedTargetStatus.Trim();

        IsBusy = true;
        try
        {
            var request = new TransitionAssetStatusRequest(
                TargetStatus: targetStatus,
                Reason: TransitionReason.Trim(),
                ExpectedRowVersion: targetAsset.RowVersion);

            var result = await _apiClient.TransitionAssetStatusAsync(targetAsset.AssetId, request);
            if (!result.IsSuccess || result.Value is null)
            {
                var title = result.ErrorKind == ApiErrorKind.Conflict
                    ? "Concurrency Conflict (409)"
                    : "Lifecycle Transition Failed";
                SetFeedback(
                    InfoBarSeverity.Error,
                    title,
                    result.ErrorMessage ?? "Asset lifecycle transition was rejected by the server.");
                return;
            }

            TransitionReason = string.Empty;
            await LoadAsync();

            SelectedAsset = Assets.FirstOrDefault(a => a.AssetId == targetAsset.AssetId) ?? SelectedAsset;
            SetFeedback(
                InfoBarSeverity.Success,
                "Asset Status Updated",
                $"Transitioned {result.Value.AssetNumber} to {result.Value.Status} (RowVersion v{result.Value.RowVersion}).");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanExecuteTransitionAsset() => !IsBusy && CanManageAssets && SelectedAsset is not null;

    [RelayCommand(CanExecute = nameof(CanExecuteInspectQrUri))]
    private async Task InspectQrUriAsync()
    {
        if (SelectedAsset is null)
        {
            return;
        }

        var targetAsset = SelectedAsset;
        IsBusy = true;
        try
        {
            var result = await _apiClient.GetAssetQrPayloadAsync(targetAsset.AssetId);
            if (!result.IsSuccess || result.Value is null)
            {
                SetFeedback(
                    InfoBarSeverity.Error,
                    "QR Payload Unavailable",
                    result.ErrorMessage ?? "Unable to retrieve opaque QR URI for the selected asset.");
                return;
            }

            var payload = result.Value;
            if (!AssetQrPayloadFormatter.TryParseOpaqueUri(payload.OpaqueUri, out _))
            {
                SetFeedback(
                    InfoBarSeverity.Error,
                    "Invalid QR URI",
                    "Server returned a non-conforming QR URI; external or malformed URIs are rejected.");
                return;
            }

            InspectedQrUri = payload.OpaqueUri;
            InspectedQrDetailText = payload.IsRevoked
                ? $"Asset {payload.AssetNumber} — REVOKED label (generated {payload.GeneratedAtUtc.ToLocalTime():g})"
                : $"Asset {payload.AssetNumber} — Active opaque URI (generated {payload.GeneratedAtUtc.ToLocalTime():g})";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanExecuteInspectQrUri() => !IsBusy && SelectedAsset is not null;

    private void UpdateSelectedAssetSummary(AssetItemViewModel? asset)
    {
        InspectedQrUri = "Not inspected";
        InspectedQrDetailText = string.Empty;

        if (asset is null)
        {
            SelectedAssetHeaderText = "No asset selected";
            SelectedAssetDetailText = "Select an asset to inspect details, transition lifecycle status, or view its opaque QR URI.";
            return;
        }

        SelectedAssetHeaderText = $"{asset.AssetNumber} · {asset.Category} ({asset.Status})";
        SelectedAssetDetailText =
            $"Site: {asset.SiteId} · Location: {asset.LocationLabel} · Condition: {asset.Condition} · Serial: {asset.SerialNumber} · Allocated: {asset.AllocatedUserSid} · RowVersion: {asset.RowVersionDisplay}";
    }

    private void ClearRegistrationForm()
    {
        NewAssetNumber = string.Empty;
        NewManufacturer = string.Empty;
        NewModel = string.Empty;
        NewSerialNumber = string.Empty;
        NewLocationLabel = string.Empty;
    }

    private void UpdateCapabilities(ActorIdentity actor)
    {
        CanManageAssets = !actor.IsDevice &&
                          actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor) &&
                          (actor.AllSitesAccess || actor.AllowedSiteIds.Count > 0);
        ManageAssetsVisibility = CanManageAssets ? Visibility.Visible : Visibility.Collapsed;
        ReadOnlyAssetsNoticeVisibility = CanManageAssets ? Visibility.Collapsed : Visibility.Visible;

        var rolesDisplay = actor.Roles.Count > 0
            ? string.Join(", ", actor.Roles.Select(r => r.ToString()))
            : "None";

        RoleScopeSummaryText = CanManageAssets
            ? $"Asset Custodian / Scoped View · Roles: {rolesDisplay}"
            : actor.HasRole(HiveRole.Auditor)
                ? $"Auditor Read-Only Scoped View · Roles: {rolesDisplay}"
                : $"Examiner Allocated Assets Only (Serials Redacted) · Roles: {rolesDisplay}";
    }

    private void ApplyUnauthenticatedState()
    {
        CanManageAssets = false;
        ManageAssetsVisibility = Visibility.Collapsed;
        ReadOnlyAssetsNoticeVisibility = Visibility.Visible;
        RoleScopeSummaryText = "Not signed in";
        Assets.Clear();
        EmptyAssetsVisibility = Visibility.Visible;
        SelectedAsset = null;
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
            meResult.ErrorMessage ?? "Sign in to load laboratory assets.");
        return null;
    }

    private void SetFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackSeverity = severity;
        FeedbackTitle = title;
        FeedbackMessage = message;
        IsFeedbackOpen = true;
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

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
