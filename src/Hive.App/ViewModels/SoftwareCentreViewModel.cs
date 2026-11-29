using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public sealed class SoftwareCentreProductItemViewModel
{
    public SoftwareCentreProductItemViewModel(SoftwareCentreCatalogEntryDto dto)
    {
        Dto = dto;
        ProductId = dto.ProductId;
        Name = dto.Name;
        Publisher = dto.Publisher;
        Category = dto.Category;
        Description = dto.Description;
        InstalledVersionDisplay = string.IsNullOrWhiteSpace(dto.InstalledVersionRaw) ? "Not installed" : dto.InstalledVersionRaw;
        ComplianceStatusDisplay = string.IsNullOrWhiteSpace(dto.ComplianceStatus) ? "Unknown" : dto.ComplianceStatus;
        LicenceSummary = dto.LicenceEntitlementLimit is int limit
            ? $"Licences: {dto.LicenceEntitlementUsed}/{limit}"
            : "Licences: Unrestricted";
        AccessModeBadge = dto.SelfServiceEnabled ? "Self-Service" : "Approval Required";
        Subtitle = $"{Publisher} · {Category} · {AccessModeBadge} · Installed: {InstalledVersionDisplay}";
    }

    public SoftwareCentreCatalogEntryDto Dto { get; }
    public Guid ProductId { get; }
    public string Name { get; }
    public string Publisher { get; }
    public string Category { get; }
    public string Description { get; }
    public string InstalledVersionDisplay { get; }
    public string ComplianceStatusDisplay { get; }
    public string LicenceSummary { get; }
    public string AccessModeBadge { get; }
    public string Subtitle { get; }
}

public sealed class SoftwareCentreReleaseItemViewModel
{
    public SoftwareCentreReleaseItemViewModel(SoftwareCentreReleaseViewDto dto)
    {
        Dto = dto;
        ReleaseId = dto.ReleaseId;
        VersionRaw = dto.VersionRaw;
        ApprovalState = dto.ApprovalState;
        EligibilityHeadline = dto.IsEligibleForSelfService
            ? "Eligible (Self-Service)"
            : $"Status: {dto.IneligibilityReasonCode}";
        ReleaseNotesPlain = string.IsNullOrWhiteSpace(dto.ReleaseNotesPlain)
            ? "No plain-text release notes provided."
            : dto.ReleaseNotesPlain;
        DetailsLine =
            $"Installer: {dto.InstallerType} · Size: {FormatBytes(dto.PackageSizeBytes)} · Validation: {dto.ValidationReference}" +
            (dto.DependencyReleaseIds.Count > 0 ? $" · {dto.DependencyReleaseIds.Count} dependencies" : string.Empty) +
            (dto.IsHistorical ? " · Historical" : " · Current");
    }

    public SoftwareCentreReleaseViewDto Dto { get; }
    public Guid ReleaseId { get; }
    public string VersionRaw { get; }
    public string ApprovalState { get; }
    public string EligibilityHeadline { get; }
    public string ReleaseNotesPlain { get; }
    public string DetailsLine { get; }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KiB";
        return $"{bytes / (1024.0 * 1024.0):F1} MiB";
    }
}

public sealed class SoftwareCentreRequestItemViewModel
{
    public SoftwareCentreRequestItemViewModel(SoftwareCentreRequestDto dto)
    {
        Dto = dto;
        RequestId = dto.RequestId;
        Summary = $"{dto.Kind} · {dto.State} · {dto.ReasonCode}";
        DetailLine = string.IsNullOrWhiteSpace(dto.Message)
            ? $"Updated {dto.UpdatedAtUtc.ToLocalTime():g}"
            : $"{dto.Message} ({dto.UpdatedAtUtc.ToLocalTime():g})";
    }

    public SoftwareCentreRequestDto Dto { get; }
    public Guid RequestId { get; }
    public string Summary { get; }
    public string DetailLine { get; }
}

public sealed class SoftwareCentreHistoryItemViewModel
{
    public SoftwareCentreHistoryItemViewModel(SoftwareCentreHistoryEntryDto dto)
    {
        Summary = $"{dto.Action} ({dto.State}) · {dto.ReasonCode}";
        TimestampAndActor = $"{dto.OccurredAtUtc.ToLocalTime():g} · {dto.ActorSid}";
        Message = dto.Message ?? string.Empty;
    }

    public string Summary { get; }
    public string TimestampAndActor { get; }
    public string Message { get; }
}

public sealed partial class SoftwareCentreViewModel : ObservableObject
{
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;

    public ObservableCollection<DeviceSummaryDto> Devices { get; } = [];
    public ObservableCollection<string> Categories { get; } = ["All"];
    public ObservableCollection<SoftwareCentreProductItemViewModel> Products { get; } = [];
    public ObservableCollection<SoftwareCentreReleaseItemViewModel> SelectedProductReleases { get; } = [];
    public ObservableCollection<MaintenanceWindowDto> MaintenanceWindows { get; } = [];
    public ObservableCollection<SoftwareCentreRequestItemViewModel> Requests { get; } = [];
    public ObservableCollection<SoftwareCentreHistoryItemViewModel> History { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    public partial bool IsBusy { get; set; }

    public bool IsNotBusy => !IsBusy;

    [ObservableProperty]
    public partial bool IsFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity FeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string FeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FeedbackMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FeatureBannerText { get; set; } = "Self-service execution status unknown.";

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedCategory { get; set; } = "All";

    [ObservableProperty]
    public partial DeviceSummaryDto? SelectedDevice { get; set; }

    [ObservableProperty]
    public partial SoftwareCentreProductItemViewModel? SelectedProduct { get; set; }

    [ObservableProperty]
    public partial SoftwareCentreReleaseItemViewModel? SelectedRelease { get; set; }

    [ObservableProperty]
    public partial MaintenanceWindowDto? SelectedMaintenanceWindow { get; set; }

    [ObservableProperty]
    public partial SoftwareCentreRequestItemViewModel? SelectedRequest { get; set; }

    [ObservableProperty]
    public partial string DeferReasonText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RollbackMigrationNotesText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Visibility ApproverControlsVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility RollbackControlsVisibility { get; set; } = Visibility.Collapsed;

    public SoftwareCentreViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
    }

    partial void OnSelectedProductChanged(SoftwareCentreProductItemViewModel? value)
    {
        SelectedProductReleases.Clear();
        if (value is null)
        {
            SelectedRelease = null;
            return;
        }

        foreach (var rel in value.Dto.Releases)
        {
            SelectedProductReleases.Add(new SoftwareCentreReleaseItemViewModel(rel));
        }

        SelectedRelease = SelectedProductReleases.FirstOrDefault();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            UpdateRoleCapabilities();

            var devicesResult = _mainViewModel.HasSupervisorScope
                ? await _apiClient.GetWorkstationsAsync()
                : await _apiClient.GetMyWorkstationsAsync();

            var previousDeviceId = SelectedDevice?.DeviceId;
            Devices.Clear();
            if (devicesResult.IsSuccess && devicesResult.Value is not null)
            {
                foreach (var dev in devicesResult.Value)
                {
                    Devices.Add(dev);
                }
            }

            SelectedDevice = Devices.FirstOrDefault(d => d.DeviceId == previousDeviceId) ?? Devices.FirstOrDefault();

            var catalogResult = await _apiClient.GetSoftwareCentreCatalogAsync(
                SelectedDevice?.DeviceId,
                SearchText,
                SelectedCategory);

            if (!catalogResult.IsSuccess || catalogResult.Value is null)
            {
                ShowFeedback(InfoBarSeverity.Warning, "Software Centre Unavailable", catalogResult.ErrorMessage ?? "Unable to load Software Centre catalogue.");
                return;
            }

            FeatureBannerText = catalogResult.Value.FeatureStatus.SelfServiceExecutionEnabled
                ? "Self-Service Execution: Enabled (P5 signed MSI & protected-workload guard active)"
                : "Self-Service Execution: Disabled by policy (Catalogue & Approval Request Mode)";

            var previousProductId = SelectedProduct?.ProductId;
            var knownCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "All" };

            Products.Clear();
            foreach (var item in catalogResult.Value.Items)
            {
                knownCategories.Add(item.Category);
                Products.Add(new SoftwareCentreProductItemViewModel(item));
            }

            var prevCat = SelectedCategory;
            Categories.Clear();
            foreach (var cat in knownCategories.OrderBy(c => c == "All" ? string.Empty : c, StringComparer.OrdinalIgnoreCase))
            {
                Categories.Add(cat);
            }

            SelectedCategory = Categories.Contains(prevCat) ? prevCat : "All";
            SelectedProduct = Products.FirstOrDefault(p => p.ProductId == previousProductId) ?? Products.FirstOrDefault();

            var windowsResult = await _apiClient.GetMaintenanceWindowsAsync(SelectedDevice?.SiteId);
            MaintenanceWindows.Clear();
            if (windowsResult.IsSuccess && windowsResult.Value is not null)
            {
                foreach (var win in windowsResult.Value.Where(w => w.IsActive))
                {
                    MaintenanceWindows.Add(win);
                }
            }

            var reqResult = await _apiClient.GetSoftwareCentreRequestsAsync(SelectedDevice?.DeviceId);
            Requests.Clear();
            if (reqResult.IsSuccess && reqResult.Value is not null)
            {
                foreach (var req in reqResult.Value)
                {
                    Requests.Add(new SoftwareCentreRequestItemViewModel(req));
                }
            }

            var histResult = await _apiClient.GetSoftwareCentreHistoryAsync(SelectedDevice?.DeviceId);
            History.Clear();
            if (histResult.IsSuccess && histResult.Value is not null)
            {
                foreach (var entry in histResult.Value)
                {
                    History.Add(new SoftwareCentreHistoryItemViewModel(entry));
                }
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RequestOrInstallAsync()
    {
        if (SelectedDevice is null || SelectedProduct is null || SelectedRelease is null)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Selection Required", "Select a target workstation, product, and release first.");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _apiClient.CreateSoftwareCentreRequestAsync(
                new CreateSoftwareCentreRequest(
                    SelectedDevice.DeviceId,
                    SelectedProduct.ProductId,
                    SelectedRelease.ReleaseId,
                    IdempotencyKey: $"ui-{SelectedDevice.DeviceId:N}-{SelectedRelease.ReleaseId:N}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
                    MaintenanceWindowId: SelectedMaintenanceWindow?.WindowId,
                    CreateSupportTicketIfApprovalRequired: true));

            if (!result.IsSuccess || result.Value is null)
            {
                ShowFeedback(InfoBarSeverity.Error, "Request Rejected", result.ErrorMessage ?? "Software Centre rejected the request.");
                return;
            }

            ShowFeedback(
                InfoBarSeverity.Success,
                $"Request {result.Value.State}",
                result.Value.Message ?? result.Value.ReasonCode);
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshAsync();
    }

    [RelayCommand]
    public async Task DeferSelectedRequestAsync()
    {
        if (SelectedRequest is null)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Select a Request", "Choose an active request to defer.");
            return;
        }

        var reason = string.IsNullOrWhiteSpace(DeferReasonText) ? "User deferred from Software Centre" : DeferReasonText.Trim();
        IsBusy = true;
        try
        {
            var result = await _apiClient.DeferSoftwareCentreRequestAsync(
                SelectedRequest.RequestId,
                new DeferSoftwareCentreRequest(DateTimeOffset.UtcNow.AddHours(2), reason));

            if (!result.IsSuccess)
            {
                ShowFeedback(InfoBarSeverity.Error, "Defer Failed", result.ErrorMessage ?? "Unable to defer request.");
                return;
            }

            ShowFeedback(InfoBarSeverity.Informational, "Request Deferred", "Deployment request deferred for 2 hours.");
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshAsync();
    }

    [RelayCommand]
    public async Task ApproveSelectedRequestAsync()
    {
        if (SelectedRequest is null)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Select a Request", "Choose a pending approval request.");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _apiClient.ApproveSoftwareCentreRequestAsync(
                SelectedRequest.RequestId,
                new ApproveSoftwareCentreRequest("Approved via Software Centre", SelectedMaintenanceWindow?.WindowId));

            if (!result.IsSuccess)
            {
                ShowFeedback(InfoBarSeverity.Error, "Approval Denied", result.ErrorMessage ?? "Unable to approve request.");
                return;
            }

            ShowFeedback(InfoBarSeverity.Success, "Request Approved", "Software Centre request approved.");
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshAsync();
    }

    [RelayCommand]
    public async Task RollbackToSelectedReleaseAsync()
    {
        if (SelectedDevice is null || SelectedProduct is null || SelectedRelease is null)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Selection Required", "Select a workstation, product, and older approved rollback target release.");
            return;
        }

        var currentActive = SelectedProduct.Dto.Releases.FirstOrDefault(r => r.IsActiveApproved);
        if (currentActive is null)
        {
            ShowFeedback(InfoBarSeverity.Warning, "No Active Release", "Current active release could not be identified for rollback comparison.");
            return;
        }

        var migrationNotes = string.IsNullOrWhiteSpace(RollbackMigrationNotesText)
            ? SelectedRelease.Dto.MigrationNotes ?? string.Empty
            : RollbackMigrationNotesText.Trim();

        if (string.IsNullOrWhiteSpace(migrationNotes))
        {
            ShowFeedback(InfoBarSeverity.Warning, "Migration Notes Required", "Enter documented configuration/data migration notes before authorizing rollback.");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _apiClient.CreateSoftwareRollbackRequestAsync(
                new CreateSoftwareRollbackRequest(
                    SelectedDevice.DeviceId,
                    SelectedProduct.ProductId,
                    currentActive.ReleaseId,
                    SelectedRelease.ReleaseId,
                    migrationNotes,
                    "Authorized Software Centre rollback"));

            if (!result.IsSuccess || result.Value is null)
            {
                ShowFeedback(InfoBarSeverity.Error, "Rollback Rejected", result.ErrorMessage ?? "Rollback request was rejected.");
                return;
            }

            ShowFeedback(InfoBarSeverity.Success, $"Rollback {result.Value.State}", result.Value.Message ?? result.Value.ReasonCode);
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshAsync();
    }

    private void UpdateRoleCapabilities()
    {
        var rawRoles = _mainViewModel.CurrentUser?.Roles ?? [];
        var roles = new HashSet<HiveRole>();
        foreach (var raw in rawRoles)
        {
            if (Enum.TryParse<HiveRole>(raw, ignoreCase: true, out var parsed))
            {
                roles.Add(parsed);
            }
        }

        ApproverControlsVisibility = roles.Any(r => r is HiveRole.SoftwareApprover or HiveRole.Supervisor or HiveRole.Administrator)
            ? Visibility.Visible
            : Visibility.Collapsed;
        RollbackControlsVisibility = roles.Any(r => r is HiveRole.SoftwareAdmin or HiveRole.SoftwareApprover or HiveRole.Administrator)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ShowFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackSeverity = severity;
        FeedbackTitle = title;
        FeedbackMessage = message;
        IsFeedbackOpen = true;
    }
}
