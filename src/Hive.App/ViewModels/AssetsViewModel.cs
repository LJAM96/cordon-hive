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

public sealed class AssetAssignmentItemViewModel
{
    public AssetAssignmentItemViewModel(AssetAssignmentDto dto)
    {
        var toText = dto.ValidToUtc is { } ended ? ended.ToLocalTime().ToString("g") : "Present";
        var target = !string.IsNullOrWhiteSpace(dto.AssignedUserSid)
            ? dto.AssignedUserSid
            : dto.AssignedDeviceId is { } did
                ? $"Device {did.ToString("D")[..8]}"
                : dto.LocationLabel ?? "Unassigned";
        Header = $"{target} · {dto.ValidFromUtc.ToLocalTime():g} → {toText}";
        Detail = $"{dto.Reason} (Assigned by {dto.AssignedBySid})";
    }

    public string Header { get; }
    public string Detail { get; }
}

public sealed class AssetEventItemViewModel
{
    public AssetEventItemViewModel(AssetEventDto dto)
    {
        var transition = !string.IsNullOrWhiteSpace(dto.PreviousStatus) || !string.IsNullOrWhiteSpace(dto.NewStatus)
            ? $" ({dto.PreviousStatus ?? "—"} → {dto.NewStatus ?? "—"})"
            : string.Empty;
        Header = $"{dto.EventType}{transition} · {dto.OccurredAtUtc.ToLocalTime():g}";
        Detail = $"{dto.Reason} · Actor {dto.ActorSid}";
    }

    public string Header { get; }
    public string Detail { get; }
}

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

public sealed partial class AssetsViewModel : ObservableObject, IAuthStateResettable
{
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private readonly List<AssetItemViewModel> _allAssets = [];
    private readonly List<UserAccountDto> _cachedUsers = [];
    private readonly List<DeviceSummaryDto> _cachedDevices = [];
    private CancellationTokenSource? _detailCts;

    public IReadOnlyList<UserAccountDto> CachedUsers => _cachedUsers;
    public IReadOnlyList<DeviceSummaryDto> CachedDevices => _cachedDevices;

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

    public string[] CategoryFilterOptions { get; } =
    [
        "All",
        nameof(AssetCategory.Workstation),
        nameof(AssetCategory.Monitor),
        nameof(AssetCategory.LabStorage),
        nameof(AssetCategory.ForensicWriteBlocker),
        nameof(AssetCategory.LicenceDongle),
        nameof(AssetCategory.MobileExtractionEquipment),
        nameof(AssetCategory.AdapterCable),
        nameof(AssetCategory.SpareHardware)
    ];

    public string[] StatusFilterOptions { get; } =
    [
        "All",
        nameof(AssetStatus.Available),
        nameof(AssetStatus.Allocated),
        nameof(AssetStatus.Damaged),
        nameof(AssetStatus.Missing),
        nameof(AssetStatus.Quarantined),
        nameof(AssetStatus.Repair),
        nameof(AssetStatus.Retired)
    ];

    public string[] ConditionFilterOptions { get; } =
    [
        "All",
        nameof(AssetCondition.Good),
        nameof(AssetCondition.Fair),
        nameof(AssetCondition.Degraded),
        nameof(AssetCondition.Damaged),
        nameof(AssetCondition.Unknown)
    ];

    public string[] VerificationConditionOptions { get; } =
    [
        nameof(AssetCondition.Good),
        nameof(AssetCondition.Fair),
        nameof(AssetCondition.Degraded),
        nameof(AssetCondition.Damaged)
    ];

    public string[] TransitionStatusOptions { get; } =
    [
        nameof(AssetStatus.Available),
        nameof(AssetStatus.Damaged),
        nameof(AssetStatus.Missing),
        nameof(AssetStatus.Repair),
        nameof(AssetStatus.Retired)
    ];

    public ObservableCollection<string> SiteFilterOptions { get; } = ["All"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyPropertyChangedFor(nameof(LoadingVisibility))]
    [NotifyPropertyChangedFor(nameof(CanManageSelectedAsset))]
    [NotifyPropertyChangedFor(nameof(CanRevokeQrSelectedAsset))]
    [NotifyCanExecuteChangedFor(nameof(CreateAssetCommand))]
    [NotifyCanExecuteChangedFor(nameof(TransitionSelectedAssetCommand))]
    [NotifyCanExecuteChangedFor(nameof(InspectQrUriCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedCategoryFilter { get; set; } = "All";

    [ObservableProperty]
    public partial string SelectedStatusFilter { get; set; } = "All";

    [ObservableProperty]
    public partial string SelectedConditionFilter { get; set; } = "All";

    [ObservableProperty]
    public partial string SelectedSiteFilter { get; set; } = "All";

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
    [NotifyPropertyChangedFor(nameof(CanManageSelectedAsset))]
    [NotifyPropertyChangedFor(nameof(CanRevokeQrSelectedAsset))]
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
    [NotifyPropertyChangedFor(nameof(HasSelectedAssetVisibility))]
    [NotifyPropertyChangedFor(nameof(CanManageSelectedAsset))]
    [NotifyPropertyChangedFor(nameof(CanRevokeQrSelectedAsset))]
    [NotifyCanExecuteChangedFor(nameof(TransitionSelectedAssetCommand))]
    [NotifyCanExecuteChangedFor(nameof(InspectQrUriCommand))]
    public partial AssetItemViewModel? SelectedAsset { get; set; }

    [ObservableProperty]
    public partial string SelectedAssetHeaderText { get; set; } = "No asset selected";

    [ObservableProperty]
    public partial string SelectedAssetDetailText { get; set; } = "Select an asset to inspect details, transition lifecycle status, or view its opaque QR URI.";

    [ObservableProperty]
    public partial string SelectedAssetWarrantyText { get; set; } = "-";

    [ObservableProperty]
    public partial string SelectedAssetFirmwareText { get; set; } = "-";

    [ObservableProperty]
    public partial string SelectedAssetVerificationText { get; set; } = "-";

    [ObservableProperty]
    public partial string SelectedAssetNotesText { get; set; } = "None";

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

    public Visibility HasSelectedAssetVisibility => SelectedAsset is not null ? Visibility.Visible : Visibility.Collapsed;

    public bool CanManageSelectedAsset => !IsBusy && CanManageAssets && SelectedAsset is not null;

    public bool CanRevokeQrSelectedAsset => CanManageSelectedAsset && SelectedAsset is { Dto.QrLabelRevoked: false };

    public ObservableCollection<AssetItemViewModel> Assets { get; } = [];
    public ObservableCollection<AssetAssignmentItemViewModel> AssetAssignmentHistory { get; } = [];
    public ObservableCollection<AssetEventItemViewModel> AssetEventHistory { get; } = [];

    public AssetsViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
    }

    public void ClearSensitiveState() => ApplyUnauthenticatedState();

    partial void OnSearchTextChanged(string value) => ApplyFilters();
    partial void OnSelectedCategoryFilterChanged(string value) => ApplyFilters();
    partial void OnSelectedStatusFilterChanged(string value) => ApplyFilters();
    partial void OnSelectedConditionFilterChanged(string value) => ApplyFilters();
    partial void OnSelectedSiteFilterChanged(string value) => ApplyFilters();

    partial void OnSelectedAssetChanged(AssetItemViewModel? value)
    {
        UpdateSelectedAssetSummary(value);
        if (value is not null)
        {
            _ = LoadSelectedAssetDetailAsync(value.AssetId);
        }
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

            var assetsTask = _apiClient.GetAssetsAsync();
            Task? auxTask = CanManageAssets ? LoadManagementLookupsAsync() : null;
            if (auxTask is not null)
            {
                await Task.WhenAll(assetsTask, auxTask);
            }
            else
            {
                await assetsTask;
            }

            var result = assetsTask.Result;
            if (!result.IsSuccess || result.Value is null)
            {
                _allAssets.Clear();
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
            _allAssets.Clear();
            var sites = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "All" };

            foreach (var dto in result.Value.OrderBy(a => a.AssetNumber, StringComparer.OrdinalIgnoreCase))
            {
                sites.Add(dto.SiteId);
                var canViewSerials = ScopeAuthorizationService.CanViewAssetSerialNumbers(actor, dto.SiteId);
                _allAssets.Add(new AssetItemViewModel(dto, canViewSerials));
            }

            var prevSite = SelectedSiteFilter;
            SiteFilterOptions.Clear();
            foreach (var site in sites.OrderBy(s => s == "All" ? string.Empty : s, StringComparer.OrdinalIgnoreCase))
            {
                SiteFilterOptions.Add(site);
            }
            SelectedSiteFilter = SiteFilterOptions.Contains(prevSite) ? prevSite : "All";

            ApplyFilters(previousId);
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

    private async Task LoadManagementLookupsAsync()
    {
        var usersTask = _apiClient.GetUsersAsync();
        var devicesTask = _apiClient.GetWorkstationsAsync();
        await Task.WhenAll(usersTask, devicesTask);

        _cachedUsers.Clear();
        if (usersTask.Result.IsSuccess && usersTask.Result.Value is not null)
        {
            _cachedUsers.AddRange(usersTask.Result.Value);
        }

        _cachedDevices.Clear();
        if (devicesTask.Result.IsSuccess && devicesTask.Result.Value is not null)
        {
            _cachedDevices.AddRange(devicesTask.Result.Value);
        }
    }

    private void ApplyFilters(Guid? preferredAssetId = null)
    {
        var query = SearchText.Trim();
        var cat = SelectedCategoryFilter;
        var status = SelectedStatusFilter;
        var cond = SelectedConditionFilter;
        var site = SelectedSiteFilter;
        var targetId = preferredAssetId ?? SelectedAsset?.AssetId;

        Assets.Clear();
        AssetItemViewModel? restored = null;
        foreach (var item in _allAssets)
        {
            if (!string.Equals(cat, "All", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Category, cat, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.Equals(status, "All", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Status, status, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.Equals(cond, "All", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Condition, cond, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.Equals(site, "All", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.SiteId, site, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(query) &&
                !item.AssetNumber.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.HardwareSummary.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.SerialNumber.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.LocationLabel.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.AllocatedUserSid.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Assets.Add(item);
            if (targetId == item.AssetId)
            {
                restored = item;
            }
        }

        EmptyAssetsVisibility = Assets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedAsset = restored ?? Assets.FirstOrDefault();
    }

    private async Task LoadSelectedAssetDetailAsync(Guid assetId)
    {
        _detailCts?.Cancel();
        _detailCts?.Dispose();
        var cts = new CancellationTokenSource();
        _detailCts = cts;

        try
        {
            var detailRes = await _apiClient.GetAssetDetailAsync(assetId, cts.Token);
            if (cts.IsCancellationRequested || SelectedAsset?.AssetId != assetId)
            {
                return;
            }

            if (!detailRes.IsSuccess || detailRes.Value is null)
            {
                return;
            }

            var d = detailRes.Value;
            SelectedAssetFirmwareText = string.IsNullOrWhiteSpace(d.FirmwareVersion) ? "Not recorded" : d.FirmwareVersion;
            SelectedAssetWarrantyText = d.WarrantyExpiresAtUtc is { } warranty
                ? $"Expires {warranty.ToLocalTime():d}"
                : "Not recorded";
            SelectedAssetVerificationText =
                $"Last: {(d.LastVerifiedAtUtc is { } lv ? lv.ToLocalTime().ToString("d") : "Never")} · Next Due: {(d.NextVerificationDueUtc is { } nv ? nv.ToLocalTime().ToString("d") : "Not scheduled")}";
            SelectedAssetNotesText = string.IsNullOrWhiteSpace(d.Notes) ? "None" : d.Notes;

            AssetAssignmentHistory.Clear();
            foreach (var assignment in d.AssignmentHistory.OrderByDescending(a => a.ValidFromUtc))
            {
                AssetAssignmentHistory.Add(new AssetAssignmentItemViewModel(assignment));
            }

            AssetEventHistory.Clear();
            foreach (var ev in d.Events.OrderByDescending(e => e.OccurredAtUtc))
            {
                AssetEventHistory.Add(new AssetEventItemViewModel(ev));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task<string?> TransferSelectedAssetAsync(
        string? assignedUserSid,
        Guid? assignedDeviceId,
        string? newLocationLabel,
        string reason)
    {
        if (SelectedAsset is null || !CanManageAssets)
        {
            return "No asset selected or insufficient permissions.";
        }

        var res = await _apiClient.TransferAssetAsync(
            SelectedAsset.AssetId,
            new TransferAssetRequest(
                assignedUserSid,
                assignedDeviceId,
                NullIfBlank(newLocationLabel),
                reason,
                SelectedAsset.RowVersion));

        if (!res.IsSuccess || res.Value is null)
        {
            return res.ErrorMessage ?? "Transfer custody failed.";
        }

        await LoadAsync();
        SetFeedback(InfoBarSeverity.Success, "Custody Transferred", $"Transferred {res.Value.AssetNumber} (RowVersion v{res.Value.RowVersion}).");
        return null;
    }

    public async Task<string?> VerifySelectedAssetAsync(
        string condition,
        string reason,
        int nextVerificationDays,
        string? reportRef)
    {
        if (SelectedAsset is null || !CanManageAssets)
        {
            return "No asset selected or insufficient permissions.";
        }

        var nextDue = DateTimeOffset.UtcNow.AddDays(Math.Clamp(nextVerificationDays, 1, 1825));
        var res = await _apiClient.VerifyAssetAsync(
            SelectedAsset.AssetId,
            new VerifyAssetRequest(
                condition,
                reason,
                SelectedAsset.RowVersion,
                nextDue,
                NullIfBlank(reportRef)));

        if (!res.IsSuccess || res.Value is null)
        {
            return res.ErrorMessage ?? "Asset verification failed.";
        }

        await LoadAsync();
        SetFeedback(InfoBarSeverity.Success, "Asset Verified", $"Verified {res.Value.AssetNumber} ({res.Value.Condition}).");
        return null;
    }

    public async Task<string?> RevokeSelectedAssetQrAsync(string reason)
    {
        if (SelectedAsset is null || !CanManageAssets)
        {
            return "No asset selected or insufficient permissions.";
        }

        var res = await _apiClient.RevokeAssetQrAsync(
            SelectedAsset.AssetId,
            new RevokeAssetQrRequest(reason, SelectedAsset.RowVersion));

        if (!res.IsSuccess)
        {
            return res.ErrorMessage ?? "QR label revocation failed.";
        }

        await LoadAsync();
        SetFeedback(InfoBarSeverity.Success, "QR Label Revoked", $"Revoked QR code label for {SelectedAsset?.AssetNumber}.");
        return null;
    }

    public async Task ReconcileDeviceAsync(Guid deviceId)
    {
        if (!CanManageAssets || deviceId == Guid.Empty)
        {
            SetFeedback(InfoBarSeverity.Warning, "Workstation Required", "Select a workstation to reconcile with hardware inventory.");
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _apiClient.ReconcileDeviceAssetsAsync(deviceId);
            if (!res.IsSuccess || res.Value is null)
            {
                SetFeedback(InfoBarSeverity.Error, "Reconciliation Failed", res.ErrorMessage ?? "Unable to reconcile workstation hardware.");
                return;
            }

            var reviewNeeded = res.Value.Count(c => c.RequiresManualReview);
            var summary = string.Join(" | ", res.Value.Take(4).Select(c => $"{c.Outcome}: {c.ObservedModel ?? c.ReasonCode}"));
            SetFeedback(
                reviewNeeded > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                $"Asset Reconciliation ({res.Value.Count} item(s))",
                string.IsNullOrWhiteSpace(summary)
                    ? "Hardware inventory reconciled with laboratory assets."
                    : $"{reviewNeeded} manual review(s) · {summary}");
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
        AssetAssignmentHistory.Clear();
        AssetEventHistory.Clear();

        if (asset is null)
        {
            SelectedAssetHeaderText = "No asset selected";
            SelectedAssetDetailText = "Select an asset to inspect details, transition lifecycle status, or view its opaque QR URI.";
            SelectedAssetWarrantyText = "-";
            SelectedAssetFirmwareText = "-";
            SelectedAssetVerificationText = "-";
            SelectedAssetNotesText = "None";
            return;
        }

        SelectedAssetHeaderText = $"{asset.AssetNumber} · {asset.Category} ({asset.Status})";
        SelectedAssetDetailText =
            $"Site: {asset.SiteId} · Location: {asset.LocationLabel} · Condition: {asset.Condition} · Serial: {asset.SerialNumber} · Allocated: {asset.AllocatedUserSid} · RowVersion: {asset.RowVersionDisplay}";
        SelectedAssetWarrantyText = "Loading...";
        SelectedAssetFirmwareText = "Loading...";
        SelectedAssetVerificationText = "Loading...";
        SelectedAssetNotesText = "Loading...";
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
        _detailCts?.Cancel();
        CanManageAssets = false;
        ManageAssetsVisibility = Visibility.Collapsed;
        ReadOnlyAssetsNoticeVisibility = Visibility.Visible;
        RoleScopeSummaryText = "Not signed in";
        _allAssets.Clear();
        _cachedUsers.Clear();
        _cachedDevices.Clear();
        Assets.Clear();
        AssetAssignmentHistory.Clear();
        AssetEventHistory.Clear();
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
