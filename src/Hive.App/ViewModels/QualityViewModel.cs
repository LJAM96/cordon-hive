using System.Collections.ObjectModel;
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
    public ValidationRecordItemViewModel(ValidationRecordDto dto)
    {
        Dto = dto;
        ValidationRecordId = dto.ValidationRecordId;
        Headline = $"Rev {dto.RevisionNumber} · {dto.Status} · Scope: {dto.ValidationScope}";
        Details =
            $"Intended: {dto.IntendedUse} · Modules: {dto.Modules.Count} · Review due: {dto.ReviewDueUtc.ToLocalTime():d}" +
            (string.IsNullOrWhiteSpace(dto.ReportReference) ? string.Empty : $" · Report: {dto.ReportReference}");
        Limitations = $"Limitations: {dto.MethodLimitations}";
    }

    public ValidationRecordDto Dto { get; }
    public Guid ValidationRecordId { get; }
    public string Headline { get; }
    public string Details { get; }
    public string Limitations { get; }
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

public sealed partial class QualityViewModel : ObservableObject
{
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;

    public ObservableCollection<ValidationRecordItemViewModel> ValidationRecords { get; } = [];
    public ObservableCollection<AsOfReportRowViewModel> AsOfItems { get; } = [];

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
    public partial ValidationRecordItemViewModel? SelectedRecord { get; set; }

    [ObservableProperty]
    public partial string AsOfDateInputText { get; set; } = DateTimeOffset.UtcNow.ToString("O");

    [ObservableProperty]
    public partial string PolicyCaveatText { get; set; } = QualityReportExporter.StandardPolicyCaveat;

    [ObservableProperty]
    public partial string ExportPreviewText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Visibility ApproverControlsVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility ExportControlsVisibility { get; set; } = Visibility.Collapsed;

    public QualityViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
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

            var recordsResult = await _apiClient.GetValidationRecordsAsync();
            ValidationRecords.Clear();
            if (recordsResult.IsSuccess && recordsResult.Value is not null)
            {
                foreach (var rec in recordsResult.Value)
                {
                    ValidationRecords.Add(new ValidationRecordItemViewModel(rec));
                }

                SelectedRecord = ValidationRecords.FirstOrDefault();
            }
            else if (!recordsResult.IsSuccess)
            {
                ShowFeedback(InfoBarSeverity.Warning, "Register Unavailable", recordsResult.ErrorMessage ?? "Unable to load validation records.");
            }

            await QueryAsOfCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ApproveSelectedAsync()
    {
        if (SelectedRecord is null)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Selection Required", "Select a validation record to approve.");
            return;
        }

        IsBusy = true;
        try
        {
            var resp = await _apiClient.ReviewValidationRecordAsync(
                SelectedRecord.ValidationRecordId,
                new ReviewValidationRecordRequest(Approve: true, "Independent QA approval recorded"));
            if (!resp.IsSuccess)
            {
                ShowFeedback(InfoBarSeverity.Error, "Approval Denied", resp.ErrorMessage ?? "Unable to approve validation record.");
                return;
            }

            ShowFeedback(InfoBarSeverity.Success, "Validation Approved", $"Revision {resp.Value?.RevisionNumber} approved.");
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
        var asOf = ParseAsOfOrNow();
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
            ShowFeedback(InfoBarSeverity.Success, "Export Generated", "Formula-safe CSV as-of report generated.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task QueryAsOfCoreAsync()
    {
        var asOf = ParseAsOfOrNow();
        var result = await _apiClient.GetAsOfComplianceReportAsync(asOf);
        AsOfItems.Clear();
        if (!result.IsSuccess || result.Value is null)
        {
            return;
        }

        PolicyCaveatText = $"{result.Value.PolicyCaveat} (As-Of UTC: {result.Value.AsOfUtc:u}, Scope: {result.Value.ScopeSummary})";
        foreach (var item in result.Value.Items)
        {
            AsOfItems.Add(new AsOfReportRowViewModel(item));
        }
    }

    private DateTimeOffset ParseAsOfOrNow() =>
        DateTimeOffset.TryParse(AsOfDateInputText, out var parsed)
            ? parsed.ToUniversalTime()
            : DateTimeOffset.UtcNow;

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

        ApproverControlsVisibility = roles.Any(r => r is HiveRole.SoftwareApprover or HiveRole.Administrator)
            ? Visibility.Visible
            : Visibility.Collapsed;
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
