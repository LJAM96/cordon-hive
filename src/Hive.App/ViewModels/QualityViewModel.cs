using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Hive.Domain.Software;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public sealed class ValidationRecordItemViewModel
{
    public ValidationRecordItemViewModel(ValidationRecordDto dto, string productName)
    {
        Dto = dto;
        ValidationRecordId = dto.ValidationRecordId;
        ProductName = productName;
        Status = dto.Status;
        IsApproved = string.Equals(dto.Status, "Approved", StringComparison.OrdinalIgnoreCase);
        IsWithdrawn = string.Equals(dto.Status, "Withdrawn", StringComparison.OrdinalIgnoreCase) ||
                      dto.RevokedAtUtc.HasValue;

        var now = DateTimeOffset.UtcNow;
        IsOverdueOrExpiring = !IsWithdrawn && dto.ReviewDueUtc <= now.AddDays(30);
        ReviewAlertText = IsWithdrawn
            ? $"Withdrawn: {dto.RevokedReason ?? "superseded"}"
            : dto.ReviewDueUtc <= now
                ? "REVIEW OVERDUE"
                : dto.ReviewDueUtc <= now.AddDays(30)
                    ? "Review due within 30 days"
                    : string.Empty;
        ReviewAlertVisibility = string.IsNullOrEmpty(ReviewAlertText) ? Visibility.Collapsed : Visibility.Visible;

        Headline = $"{productName} · Rev {dto.RevisionNumber} · {dto.Status}";
        Details =
            $"Scope: {dto.ValidationScope} · Intended: {dto.IntendedUse} · Modules: {dto.Modules.Count} · Review due: {dto.ReviewDueUtc.ToLocalTime():d}" +
            (string.IsNullOrWhiteSpace(dto.ReportReference) ? string.Empty : $" · Report: {dto.ReportReference}");
        Limitations = $"Limitations: {dto.MethodLimitations}";
        AccessibilityName = $"{Headline}, {Details}";
    }

    public ValidationRecordDto Dto { get; }
    public Guid ValidationRecordId { get; }
    public string ProductName { get; }
    public string Status { get; }
    public bool IsApproved { get; }
    public bool IsWithdrawn { get; }
    public bool IsOverdueOrExpiring { get; }
    public string ReviewAlertText { get; }
    public Visibility ReviewAlertVisibility { get; }
    public string Headline { get; }
    public string Details { get; }
    public string Limitations { get; }
    public string AccessibilityName { get; }
}

public sealed class ValidationModuleItemViewModel
{
    public ValidationModuleItemViewModel(ValidationModuleSpecDto dto)
    {
        ModuleName = dto.ModuleName;
        ExpectedVersion = dto.ExpectedVersion;
        Sha256Display = string.IsNullOrWhiteSpace(dto.ExpectedSha256) ? "SHA-256 not pinned" : dto.ExpectedSha256;
        Summary = $"{dto.ModuleName} · Expected v{dto.ExpectedVersion}";
    }

    public string ModuleName { get; }
    public string ExpectedVersion { get; }
    public string Sha256Display { get; }
    public string Summary { get; }
}

public sealed class ValidationExceptionItemViewModel
{
    public ValidationExceptionItemViewModel(ValidationExceptionDto dto, string productName)
    {
        ExceptionId = dto.ExceptionId;
        var scope = dto.DeviceId is { } did ? $"{dto.SiteId} · Device {did.ToString("D")[..8]}" : $"{dto.SiteId} (Site-wide)";
        var state = dto.RevokedAtUtc.HasValue
            ? $"Revoked ({dto.RevokedReason ?? "administrative"})"
            : dto.ExpiresAtUtc <= DateTimeOffset.UtcNow
                ? "Expired"
                : "Active";
        Headline = $"{productName} · {scope} · {state}";
        DetailLine = $"{dto.Reason} · {dto.StartsAtUtc.ToLocalTime():d} → {dto.ExpiresAtUtc.ToLocalTime():d} · Approved by {dto.ApprovedBySid}";
    }

    public Guid ExceptionId { get; }
    public string Headline { get; }
    public string DetailLine { get; }
}

public sealed class AsOfReportRowViewModel
{
    public AsOfReportRowViewModel(AsOfDeviceComplianceItemDto dto)
    {
        Headline = $"{dto.Hostname} ({dto.SiteId}) · {dto.ProductName} · {dto.Status} ({dto.ReasonCode})";
        Detail = string.IsNullOrWhiteSpace(dto.Reason) ? dto.CoverageCaveat : $"{dto.Reason} — {dto.CoverageCaveat}";
    }

    public string Headline { get; }
    public string Detail { get; }
}

public sealed partial class QualityViewModel : ObservableObject, IAuthStateResettable
{
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private readonly List<ValidationRecordItemViewModel> _allRecords = [];

    public ObservableCollection<ValidationRecordItemViewModel> ValidationRecords { get; } = [];
    public ObservableCollection<ValidationModuleItemViewModel> SelectedRecordModules { get; } = [];
    public ObservableCollection<ValidationExceptionItemViewModel> ValidationExceptions { get; } = [];
    public ObservableCollection<AsOfReportRowViewModel> AsOfItems { get; } = [];
    public ObservableCollection<SoftwareProductDto> ProductChoices { get; } = [];
    public ObservableCollection<SoftwareReleaseDto> ReleaseChoices { get; } = [];

    public IReadOnlyList<string> StatusFilterOptions { get; } = new[]
    {
        "All",
        "Approved",
        "Draft",
        "Withdrawn",
        "Review Due / Overdue"
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyPropertyChangedFor(nameof(LoadingVisibility))]
    [NotifyPropertyChangedFor(nameof(CanReviewSelectedButton))]
    [NotifyPropertyChangedFor(nameof(CanWithdrawSelectedButton))]
    public partial bool IsBusy { get; set; }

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

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedStatusFilter { get; set; } = "All";

    [ObservableProperty]
    public partial bool IsFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity FeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string FeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FeedbackMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReviewSelectedButton))]
    [NotifyPropertyChangedFor(nameof(CanWithdrawSelectedButton))]
    [NotifyPropertyChangedFor(nameof(HasSelectedRecordVisibility))]
    public partial ValidationRecordItemViewModel? SelectedRecord { get; set; }

    [ObservableProperty]
    public partial string SelectedRecordModulesHeader { get; set; } = "Select a validation record to inspect expected modules.";

    [ObservableProperty]
    public partial DateTimeOffset AsOfDateLocal { get; set; } = DateTimeOffset.Now;

    [ObservableProperty]
    public partial TimeSpan AsOfTimeLocal { get; set; } = DateTimeOffset.Now.TimeOfDay;

    [ObservableProperty]
    public partial string PolicyCaveatText { get; set; } = QualityReportExporter.StandardPolicyCaveat;

    [ObservableProperty]
    public partial string ExportPreviewText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LastExportPathText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReviewSelectedButton))]
    public partial bool CanReviewValidation { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWithdrawSelectedButton))]
    public partial bool CanManageValidation { get; set; }

    [ObservableProperty]
    public partial Visibility CreateControlsVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility ApproverControlsVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility ExportControlsVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility EmptyRecordsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyExceptionsVisibility { get; set; } = Visibility.Visible;

    public Visibility HasSelectedRecordVisibility =>
        SelectedRecord is not null ? Visibility.Visible : Visibility.Collapsed;

    public bool CanReviewSelectedButton =>
        !IsBusy &&
        CanReviewValidation &&
        SelectedRecord is { IsApproved: false, IsWithdrawn: false };

    public bool CanWithdrawSelectedButton =>
        !IsBusy &&
        CanManageValidation &&
        SelectedRecord is { IsWithdrawn: false };

    public QualityViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
    }

    public void ClearSensitiveState()
    {
        _allRecords.Clear();
        ValidationRecords.Clear();
        SelectedRecordModules.Clear();
        ValidationExceptions.Clear();
        AsOfItems.Clear();
        ProductChoices.Clear();
        ReleaseChoices.Clear();
        SelectedRecord = null;
        ExportPreviewText = string.Empty;
        LastExportPathText = string.Empty;
        CanReviewValidation = false;
        CanManageValidation = false;
        CreateControlsVisibility = Visibility.Collapsed;
        ApproverControlsVisibility = Visibility.Collapsed;
        ExportControlsVisibility = Visibility.Collapsed;
        EmptyRecordsVisibility = Visibility.Visible;
        EmptyExceptionsVisibility = Visibility.Visible;
        PolicyCaveatText = QualityReportExporter.StandardPolicyCaveat;
    }

    partial void OnSearchTextChanged(string value)
    {
        ApplyRecordFilters();
    }

    partial void OnSelectedStatusFilterChanged(string value)
    {
        ApplyRecordFilters();
    }

    partial void OnSelectedRecordChanged(ValidationRecordItemViewModel? value)
    {
        SelectedRecordModules.Clear();
        if (value is null)
        {
            SelectedRecordModulesHeader = "Select a validation record to inspect expected modules.";
            return;
        }

        SelectedRecordModulesHeader = $"{value.ProductName} Rev {value.Dto.RevisionNumber} — {value.Dto.Modules.Count} validated module(s) · Report SHA-256: {(string.IsNullOrWhiteSpace(value.Dto.ReportSha256) ? "None" : value.Dto.ReportSha256)}";
        foreach (var mod in value.Dto.Modules)
        {
            SelectedRecordModules.Add(new ValidationModuleItemViewModel(mod));
        }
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

            var recordsTask = _apiClient.GetValidationRecordsAsync();
            var exceptionsTask = _apiClient.GetValidationExceptionsAsync();
            var productsTask = _apiClient.GetSoftwareProductsAsync();
            var releasesTask = _apiClient.GetSoftwareReleasesAsync();

            await Task.WhenAll(recordsTask, exceptionsTask, productsTask, releasesTask);

            var productNames = new Dictionary<Guid, string>();
            ProductChoices.Clear();
            if (productsTask.Result.IsSuccess && productsTask.Result.Value is not null)
            {
                foreach (var prod in productsTask.Result.Value.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                {
                    productNames[prod.ProductId] = prod.Name;
                    ProductChoices.Add(prod);
                }
            }

            ReleaseChoices.Clear();
            if (releasesTask.Result.IsSuccess && releasesTask.Result.Value is not null)
            {
                foreach (var rel in releasesTask.Result.Value.OrderByDescending(r => r.CreatedAtUtc))
                {
                    ReleaseChoices.Add(rel);
                }
            }

            var prevRecordId = SelectedRecord?.ValidationRecordId;
            _allRecords.Clear();
            if (recordsTask.Result.IsSuccess && recordsTask.Result.Value is not null)
            {
                foreach (var rec in recordsTask.Result.Value.OrderByDescending(r => r.CreatedAtUtc))
                {
                    var name = productNames.TryGetValue(rec.ProductId, out var prodName)
                        ? prodName
                        : rec.ProductId.ToString("D")[..8];
                    _allRecords.Add(new ValidationRecordItemViewModel(rec, name));
                }

                ApplyRecordFilters(prevRecordId);
            }
            else if (!recordsTask.Result.IsSuccess)
            {
                ValidationRecords.Clear();
                EmptyRecordsVisibility = Visibility.Visible;
                ShowFeedback(InfoBarSeverity.Warning, "Register Unavailable", recordsTask.Result.ErrorMessage ?? "Unable to load validation records.");
            }

            ValidationExceptions.Clear();
            if (exceptionsTask.Result.IsSuccess && exceptionsTask.Result.Value is not null)
            {
                foreach (var ex in exceptionsTask.Result.Value.OrderByDescending(e => e.StartsAtUtc))
                {
                    var name = productNames.TryGetValue(ex.ProductId, out var prodName)
                        ? prodName
                        : ex.ProductId.ToString("D")[..8];
                    ValidationExceptions.Add(new ValidationExceptionItemViewModel(ex, name));
                }
            }

            EmptyExceptionsVisibility = ValidationExceptions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            await QueryAsOfCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyRecordFilters(Guid? preferredRecordId = null)
    {
        var query = SearchText.Trim();
        var status = SelectedStatusFilter;
        var targetId = preferredRecordId ?? SelectedRecord?.ValidationRecordId;

        ValidationRecords.Clear();
        ValidationRecordItemViewModel? restored = null;
        foreach (var rec in _allRecords)
        {
            var matchesStatus = status switch
            {
                "All" => true,
                "Review Due / Overdue" => rec.IsOverdueOrExpiring,
                _ => string.Equals(rec.Status, status, StringComparison.OrdinalIgnoreCase)
            };
            if (!matchesStatus)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(query) &&
                !rec.Headline.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !rec.Details.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !rec.Limitations.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ValidationRecords.Add(rec);
            if (targetId == rec.ValidationRecordId)
            {
                restored = rec;
            }
        }

        EmptyRecordsVisibility = ValidationRecords.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedRecord = restored ?? ValidationRecords.FirstOrDefault();
    }

    public async Task<string?> CreateValidationRecordAsync(
        Guid productId,
        Guid releaseId,
        string intendedUse,
        string validationScope,
        string methodLimitations,
        string? reportReference,
        string? moduleName,
        string? expectedVersion,
        int reviewDays)
    {
        if (!CanManageValidation)
        {
            const string denied = "Only SoftwareAdmin or Administrator roles can create validation records.";
            ShowFeedback(InfoBarSeverity.Error, "Permission Denied", denied);
            return denied;
        }

        if (productId == Guid.Empty || releaseId == Guid.Empty ||
            string.IsNullOrWhiteSpace(intendedUse) ||
            string.IsNullOrWhiteSpace(validationScope) ||
            string.IsNullOrWhiteSpace(methodLimitations))
        {
            return "Product, Release, Intended Use, Validation Scope, and Method Limitations are required.";
        }

        var modules = new List<ValidationModuleSpecDto>();
        if (!string.IsNullOrWhiteSpace(moduleName) && !string.IsNullOrWhiteSpace(expectedVersion))
        {
            modules.Add(new ValidationModuleSpecDto(moduleName.Trim(), expectedVersion.Trim(), null));
        }

        var now = DateTimeOffset.UtcNow;
        var request = new CreateValidationRecordRequest(
            ProductId: productId,
            ReleaseId: releaseId,
            SupersedesRecordId: SelectedRecord?.ProductIdMatch(productId),
            Modules: modules,
            IntendedUse: intendedUse.Trim(),
            ValidationScope: validationScope.Trim(),
            TestedOsBuild: Environment.OSVersion.Version.Build,
            ConfigProfileId: null,
            ReportReference: string.IsNullOrWhiteSpace(reportReference) ? null : reportReference.Trim(),
            ReportSha256: null,
            MethodLimitations: methodLimitations.Trim(),
            EffectiveFromUtc: now,
            ReviewDueUtc: now.AddDays(Math.Clamp(reviewDays, 30, 1095)));

        var result = await _apiClient.CreateValidationRecordAsync(request);
        if (!result.IsSuccess || result.Value is null)
        {
            return result.ErrorMessage ?? "Unable to create validation record.";
        }

        await RefreshAsync();
        ShowFeedback(
            InfoBarSeverity.Success,
            "Validation Record Created",
            $"Created Revision {result.Value.RevisionNumber} (pending independent approval).");
        return null;
    }

    [RelayCommand]
    public Task ApproveSelectedAsync() => ReviewSelectedWithReasonAsync(approve: true, "Independent QA approval recorded");

    public async Task ReviewSelectedWithReasonAsync(bool approve, string reason)
    {
        if (SelectedRecord is null)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Selection Required", "Select a validation record to review.");
            return;
        }

        IsBusy = true;
        try
        {
            var resp = await _apiClient.ReviewValidationRecordAsync(
                SelectedRecord.ValidationRecordId,
                new ReviewValidationRecordRequest(Approve: approve, string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()));
            if (!resp.IsSuccess)
            {
                ShowFeedback(InfoBarSeverity.Error, "Review Denied", resp.ErrorMessage ?? "Unable to review validation record.");
                return;
            }

            ShowFeedback(
                InfoBarSeverity.Success,
                approve ? "Validation Approved" : "Validation Review Recorded",
                $"Revision {resp.Value?.RevisionNumber} updated ({resp.Value?.Status}).");
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshAsync();
    }

    public async Task WithdrawSelectedWithReasonAsync(string reason)
    {
        if (SelectedRecord is null || string.IsNullOrWhiteSpace(reason))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var resp = await _apiClient.WithdrawValidationRecordAsync(
                SelectedRecord.ValidationRecordId,
                reason.Trim());
            if (!resp.IsSuccess)
            {
                ShowFeedback(InfoBarSeverity.Error, "Withdraw Failed", resp.ErrorMessage ?? "Unable to withdraw validation record.");
                return;
            }

            ShowFeedback(InfoBarSeverity.Success, "Validation Withdrawn", $"Revision {resp.Value?.RevisionNumber} withdrawn.");
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshAsync();
    }

    [RelayCommand]
    public async Task QueryAsOfReportAsync()
    {
        IsBusy = true;
        try
        {
            await QueryAsOfCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ExportCsvAsync()
    {
        var asOf = GetSelectedAsOfUtc();
        IsBusy = true;
        try
        {
            var result = await _apiClient.ExportAsOfComplianceReportAsync(asOf, "csv");
            if (!result.IsSuccess || result.Value is null)
            {
                ShowFeedback(InfoBarSeverity.Error, "Export Denied", result.ErrorMessage ?? "Unable to export QA report.");
                return;
            }

            ExportPreviewText = result.Value;

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var exportsDir = Path.Combine(localAppData, "CordonHive", "Exports");
            Directory.CreateDirectory(exportsDir);
            var filePath = Path.Combine(exportsDir, $"quality-asof-{asOf:yyyyMMdd-HHmmss}.csv");
            await File.WriteAllTextAsync(filePath, result.Value, Encoding.UTF8);

            LastExportPathText = $"Saved to {filePath}";
            ShowFeedback(
                InfoBarSeverity.Success,
                "As-Of CSV Exported",
                $"Formula-safe CSV report saved to {filePath}.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task QueryAsOfCoreAsync()
    {
        var asOf = GetSelectedAsOfUtc();
        var result = await _apiClient.GetAsOfComplianceReportAsync(asOf);
        AsOfItems.Clear();
        if (!result.IsSuccess || result.Value is null)
        {
            return;
        }

        PolicyCaveatText = $"{result.Value.PolicyCaveat} (As-Of Local: {result.Value.AsOfUtc.ToLocalTime():g} / UTC: {result.Value.AsOfUtc:u}, Scope: {result.Value.ScopeSummary})";
        foreach (var item in result.Value.Items)
        {
            AsOfItems.Add(new AsOfReportRowViewModel(item));
        }
    }

    private DateTimeOffset GetSelectedAsOfUtc()
    {
        var localDate = AsOfDateLocal.Date + AsOfTimeLocal;
        var unspecified = DateTime.SpecifyKind(localDate, DateTimeKind.Unspecified);
        var offset = TimeZoneInfo.Local.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset).ToUniversalTime();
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

        CanReviewValidation = roles.Any(r => r is HiveRole.SoftwareApprover or HiveRole.Administrator);
        CanManageValidation = roles.Any(r => r is HiveRole.SoftwareAdmin or HiveRole.Administrator);

        CreateControlsVisibility = CanManageValidation ? Visibility.Visible : Visibility.Collapsed;
        ApproverControlsVisibility = CanReviewValidation ? Visibility.Visible : Visibility.Collapsed;
        ExportControlsVisibility = roles.Any(r => r is HiveRole.SoftwareApprover or HiveRole.Administrator or HiveRole.Auditor)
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

internal static class ValidationRecordExtensions
{
    public static Guid? ProductIdMatch(this ValidationRecordItemViewModel record, Guid productId) =>
        record.Dto.ProductId == productId ? record.ValidationRecordId : null;
}
