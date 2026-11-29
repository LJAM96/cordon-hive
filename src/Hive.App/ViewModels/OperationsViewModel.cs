using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public sealed class ForensicOperationItemViewModel
{
    public ForensicOperationItemViewModel(ForensicOperationDto dto)
    {
        Dto = dto;
        OperationId = dto.OperationId;
        Headline = $"{dto.ProductName} {dto.ProductVersion} ({dto.OperationType}) · {dto.Status} [{dto.Confidence}]";
        ProgressDisplay = dto.ProgressPercent.HasValue
            ? $"Progress: {dto.ProgressPercent.Value:F1}%" + (dto.EtaSeconds.HasValue ? $" · ETA: {dto.EtaSeconds.Value}s ({dto.EtaMethodology ?? "adapter"})" : string.Empty)
            : "Progress: Status unavailable (non-progress / inferred source)";
        FlagsLine =
            $"Adapter: {dto.AdapterSource} · Lock: {(dto.ProtectionLockActive ? "Protected" : "Released")}" +
            (dto.IsStale ? " · STALE" : string.Empty) +
            (dto.IsStalled ? " · STALLED" : string.Empty) +
            $" · {dto.StatusNote}";
    }

    public ForensicOperationDto Dto { get; }
    public Guid OperationId { get; }
    public string Headline { get; }
    public string ProgressDisplay { get; }
    public string FlagsLine { get; }
}

public sealed partial class OperationsViewModel : ObservableObject
{
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;

    public ObservableCollection<ForensicOperationItemViewModel> ActiveOperations { get; } = [];
    public ObservableCollection<ForensicOperationItemViewModel> HistoryOperations { get; } = [];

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
    public partial ForensicOperationItemViewModel? SelectedActiveOperation { get; set; }

    [ObservableProperty]
    public partial string ReleaseReasonText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Visibility ReleaseLockControlsVisibility { get; set; } = Visibility.Collapsed;

    public OperationsViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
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

            var activeResp = await _apiClient.GetActiveForensicOperationsAsync();
            ActiveOperations.Clear();
            if (activeResp.IsSuccess && activeResp.Value is not null)
            {
                foreach (var op in activeResp.Value)
                {
                    ActiveOperations.Add(new ForensicOperationItemViewModel(op));
                }

                SelectedActiveOperation = ActiveOperations.FirstOrDefault();
            }

            var histResp = await _apiClient.GetForensicOperationHistoryAsync();
            HistoryOperations.Clear();
            if (histResp.IsSuccess && histResp.Value is not null)
            {
                foreach (var op in histResp.Value)
                {
                    HistoryOperations.Add(new ForensicOperationItemViewModel(op));
                }
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ReleaseSelectedLockAsync()
    {
        if (SelectedActiveOperation is null)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Selection Required", "Select an active protected operation.");
            return;
        }

        if (string.IsNullOrWhiteSpace(ReleaseReasonText))
        {
            ShowFeedback(InfoBarSeverity.Warning, "Reason Required", "Provide an explicit audit reason before releasing a protection lock.");
            return;
        }

        IsBusy = true;
        try
        {
            var resp = await _apiClient.ReleaseForensicOperationLockAsync(
                SelectedActiveOperation.OperationId,
                new ReleaseOperationLockRequest(ReleaseReasonText.Trim()));

            if (!resp.IsSuccess)
            {
                ShowFeedback(InfoBarSeverity.Error, "Release Denied", resp.ErrorMessage ?? "Unable to release protection lock.");
                return;
            }

            ShowFeedback(InfoBarSeverity.Success, "Protection Lock Released", "Explicitly released protection lock and recorded audit entry.");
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

        ReleaseLockControlsVisibility = roles.Any(r => r is HiveRole.Supervisor or HiveRole.Administrator)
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
