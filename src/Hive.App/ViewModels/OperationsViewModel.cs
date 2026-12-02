using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cordon.UI.Controls;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public sealed class ForensicOperationItemViewModel
{
    public ForensicOperationItemViewModel(ForensicOperationDto dto, string? resolvedHostname = null)
    {
        Dto = dto;
        OperationId = dto.OperationId;
        HostDisplay = string.IsNullOrWhiteSpace(resolvedHostname) ? dto.DeviceId.ToString("D")[..8] : resolvedHostname;
        Headline = $"{HostDisplay} · {dto.ProductName} {dto.ProductVersion} ({dto.OperationType}) · {dto.Status} [{dto.Confidence}]";
        HasProgress = dto.ProgressPercent.HasValue;
        ProgressValue = dto.ProgressPercent ?? 0.0;
        ProgressVisibility = HasProgress ? Visibility.Visible : Visibility.Collapsed;
        ProgressDisplay = dto.ProgressPercent.HasValue
            ? $"Progress: {dto.ProgressPercent.Value:F1}%" + (dto.EtaSeconds.HasValue ? $" · ETA: {dto.EtaSeconds.Value}s ({dto.EtaMethodology ?? "adapter"})" : string.Empty)
            : "Progress: Status unavailable (non-progress / inferred source)";
        StartedLocalText = dto.StartedAtUtc.ToLocalTime().ToString("g");
        UpdatedLocalText = dto.LastUpdatedAtUtc.ToLocalTime().ToString("g");
        CompletedLocalText = dto.CompletedAtUtc is { } comp ? comp.ToLocalTime().ToString("g") : "In progress";
        TimestampsLine = $"Started {StartedLocalText} · Updated {UpdatedLocalText}" +
                         (dto.CompletedAtUtc.HasValue ? $" · Completed {CompletedLocalText}" : string.Empty);
        FlagsLine =
            $"Site {dto.SiteId} · Adapter: {dto.AdapterSource} · Lock: {(dto.ProtectionLockActive ? "Protected" : "Released")}" +
            (dto.IsStale ? " · STALE" : string.Empty) +
            (dto.IsStalled ? " · STALLED" : string.Empty) +
            (string.IsNullOrWhiteSpace(dto.StatusNote) ? string.Empty : $" · {dto.StatusNote}");
        LockTone = dto.IsStalled || dto.IsStale
            ? UiTone.Critical
            : dto.ProtectionLockActive
                ? UiTone.Warning
                : UiTone.Healthy;
        LockLabel = dto.ProtectionLockActive ? "Protected" : "Unlocked";
        AccessibilityName = $"{Headline}. {ProgressDisplay}. {TimestampsLine}. {FlagsLine}";
    }

    public ForensicOperationDto Dto { get; }
    public Guid OperationId { get; }
    public string HostDisplay { get; }
    public string Headline { get; }
    public bool HasProgress { get; }
    public double ProgressValue { get; }
    public Visibility ProgressVisibility { get; }
    public string ProgressDisplay { get; }
    public string StartedLocalText { get; }
    public string UpdatedLocalText { get; }
    public string CompletedLocalText { get; }
    public string TimestampsLine { get; }
    public string FlagsLine { get; }
    public UiTone LockTone { get; }
    public string LockLabel { get; }
    public string AccessibilityName { get; }
}

public sealed partial class OperationsViewModel : ObservableObject, IAuthStateResettable
{
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private List<ForensicOperationItemViewModel> _allActive = [];
    private List<ForensicOperationItemViewModel> _allHistory = [];

    public ObservableCollection<ForensicOperationItemViewModel> ActiveOperations { get; } = [];
    public ObservableCollection<ForensicOperationItemViewModel> HistoryOperations { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyPropertyChangedFor(nameof(LoadingVisibility))]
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
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int SelectedConfidenceFilterIndex { get; set; }

    [ObservableProperty]
    public partial bool ProtectedOnlyFilter { get; set; }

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

    public Visibility EmptyActiveVisibility => !IsInitialLoad && ActiveOperations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyHistoryVisibility => !IsInitialLoad && HistoryOperations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public OperationsViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
    }

    public void ClearSensitiveState()
    {
        _allActive.Clear();
        _allHistory.Clear();
        ActiveOperations.Clear();
        HistoryOperations.Clear();
        SelectedActiveOperation = null;
        ReleaseReasonText = string.Empty;
        ReleaseLockControlsVisibility = Visibility.Collapsed;
        OnPropertyChanged(nameof(EmptyActiveVisibility));
        OnPropertyChanged(nameof(EmptyHistoryVisibility));
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilters();
    partial void OnSelectedConfidenceFilterIndexChanged(int value) => ApplyFilters();
    partial void OnProtectedOnlyFilterChanged(bool value) => ApplyFilters();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        OnPropertyChanged(nameof(EmptyActiveVisibility));
        OnPropertyChanged(nameof(EmptyHistoryVisibility));
        try
        {
            UpdateRoleCapabilities();

            var devicesTask = _apiClient.GetWorkstationsAsync();
            var activeTask = _apiClient.GetActiveForensicOperationsAsync();
            var histTask = _apiClient.GetForensicOperationHistoryAsync();
            await Task.WhenAll(devicesTask, activeTask, histTask);

            var hostLookup = devicesTask.Result.IsSuccess && devicesTask.Result.Value is not null
                ? devicesTask.Result.Value.ToDictionary(d => d.DeviceId, d => d.Hostname)
                : new Dictionary<Guid, string>();

            _allActive.Clear();
            if (activeTask.Result.IsSuccess && activeTask.Result.Value is not null)
            {
                foreach (var op in activeTask.Result.Value)
                {
                    hostLookup.TryGetValue(op.DeviceId, out var host);
                    _allActive.Add(new ForensicOperationItemViewModel(op, host));
                }
            }

            _allHistory.Clear();
            if (histTask.Result.IsSuccess && histTask.Result.Value is not null)
            {
                foreach (var op in histTask.Result.Value)
                {
                    hostLookup.TryGetValue(op.DeviceId, out var host);
                    _allHistory.Add(new ForensicOperationItemViewModel(op, host));
                }
            }

            ApplyFilters();
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(EmptyActiveVisibility));
            OnPropertyChanged(nameof(EmptyHistoryVisibility));
        }
    }

    private void ApplyFilters()
    {
        var q = SearchQuery?.Trim() ?? string.Empty;
        var siteFilter = _mainViewModel.ActiveSiteFilter;

        IEnumerable<ForensicOperationItemViewModel> FilterSet(IEnumerable<ForensicOperationItemViewModel> source)
        {
            foreach (var item in source)
            {
                if (!string.IsNullOrWhiteSpace(siteFilter) &&
                    !string.Equals(item.Dto.SiteId, siteFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (ProtectedOnlyFilter && !item.Dto.ProtectionLockActive)
                {
                    continue;
                }

                if (SelectedConfidenceFilterIndex == 1 &&
                    !string.Equals(item.Dto.Confidence, "Confirmed", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (SelectedConfidenceFilterIndex == 2 &&
                    string.Equals(item.Dto.Confidence, "Confirmed", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(q) &&
                    !item.HostDisplay.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !item.Dto.ProductName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !item.Dto.Status.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !item.Dto.AdapterSource.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                yield return item;
            }
        }

        var prevId = SelectedActiveOperation?.OperationId;
        ActiveOperations.Clear();
        ForensicOperationItemViewModel? restored = null;
        foreach (var op in FilterSet(_allActive))
        {
            ActiveOperations.Add(op);
            if (prevId == op.OperationId)
            {
                restored = op;
            }
        }
        SelectedActiveOperation = restored ?? ActiveOperations.FirstOrDefault();

        HistoryOperations.Clear();
        foreach (var op in FilterSet(_allHistory))
        {
            HistoryOperations.Add(op);
        }

        OnPropertyChanged(nameof(EmptyActiveVisibility));
        OnPropertyChanged(nameof(EmptyHistoryVisibility));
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

            ReleaseReasonText = string.Empty;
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
