using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public sealed class ComponentReleaseItemViewModel
{
    public ComponentReleaseItemViewModel(ComponentReleaseDto dto)
    {
        ReleaseId = dto.ReleaseId;
        Component = dto.Component;
        Version = dto.Version;
        Architecture = dto.Architecture;
        MonotonicSequence = dto.MonotonicSequence;
        ApprovalState = dto.ApprovalState;
        IsRevoked = dto.IsRevoked;
        CanApprove = !dto.IsRevoked &&
                     !string.Equals(dto.ApprovalState, "Approved", StringComparison.OrdinalIgnoreCase);
        CanRevoke = !dto.IsRevoked;

        HeaderText = $"{dto.Component} v{dto.Version} ({dto.Architecture})";
        StatusText = dto.IsRevoked ? "Revoked" : dto.ApprovalState;

        var keyId = dto.SignedEnvelope?.Manifest.KeyId;
        var keyText = string.IsNullOrWhiteSpace(keyId) ? "Unsigned" : $"Key {keyId}";
        var reasonText = dto.IsRevoked && !string.IsNullOrWhiteSpace(dto.RevocationReason)
            ? $" · Reason: {dto.RevocationReason}"
            : string.Empty;
        MetadataText = $"Seq {dto.MonotonicSequence} · {StatusText} · {keyText} · Created {dto.CreatedAtUtc.ToLocalTime():g}{reasonText}";
        AccessibilityName = $"{HeaderText}, {StatusText}, sequence {dto.MonotonicSequence}";
    }

    public Guid ReleaseId { get; }
    public string Component { get; }
    public string Version { get; }
    public string Architecture { get; }
    public long MonotonicSequence { get; }
    public string ApprovalState { get; }
    public bool IsRevoked { get; }
    public bool CanApprove { get; }
    public bool CanRevoke { get; }
    public string HeaderText { get; }
    public string StatusText { get; }
    public string MetadataText { get; }
    public string AccessibilityName { get; }
}

public sealed class UpdateRingItemViewModel
{
    public UpdateRingItemViewModel(UpdateRingDto dto)
    {
        RingId = dto.RingId;
        Name = dto.Name;
        SiteId = dto.SiteId;
        Stage = dto.Stage;
        IsPaused = dto.IsPaused;
        FailureCount = dto.FailureCount;
        FailurePauseThreshold = dto.FailurePauseThreshold;

        HeaderText = $"{dto.Name} ({dto.SiteId})";
        StatusText = dto.IsPaused ? "PAUSED" : "Active";
        StatusGlyph = dto.IsPaused ? "\uE769" : "\uE768";
        MetadataText = $"Stage: {dto.Stage} · Max concurrent: {dto.MaxConcurrentDevices} · Failures: {dto.FailureCount}/{dto.FailurePauseThreshold}";
        AccessibilityName = $"{HeaderText}, {StatusText}, stage {dto.Stage}, {dto.FailureCount} of {dto.FailurePauseThreshold} failures";
    }

    public Guid RingId { get; }
    public string Name { get; }
    public string SiteId { get; }
    public string Stage { get; }
    public bool IsPaused { get; }
    public int FailureCount { get; }
    public int FailurePauseThreshold { get; }
    public string HeaderText { get; }
    public string StatusText { get; }
    public string StatusGlyph { get; }
    public string MetadataText { get; }
    public string AccessibilityName { get; }
}

public sealed class ComponentRolloutAttemptItemViewModel
{
    public ComponentRolloutAttemptItemViewModel(ComponentUpdateAttemptDto dto)
    {
        AttemptId = dto.AttemptId;
        ReleaseId = dto.ReleaseId;
        RingId = dto.RingId;
        DeviceId = dto.DeviceId;
        Component = dto.Component;
        Version = dto.Version;
        MonotonicSequence = dto.MonotonicSequence;
        State = dto.State;
        LastReasonCode = dto.LastReasonCode;

        HeaderText = $"{dto.Component} v{dto.Version} · {dto.State}";
        var deviceShort = dto.DeviceId.ToString("D")[..8];
        var reasonPart = string.IsNullOrWhiteSpace(dto.LastReasonCode) ? "no reason code" : dto.LastReasonCode;
        var rollbackPart = dto.RollbackPermitId.HasValue ? " · Rollback permit" : string.Empty;
        MetadataText = $"Seq {dto.MonotonicSequence} · Device {deviceShort} · {reasonPart}{rollbackPart} · {dto.UpdatedAtUtc.ToLocalTime():g}";
        AccessibilityName = $"{HeaderText}, sequence {dto.MonotonicSequence}, device {deviceShort}, {reasonPart}";
    }

    public Guid AttemptId { get; }
    public Guid ReleaseId { get; }
    public Guid RingId { get; }
    public Guid DeviceId { get; }
    public string Component { get; }
    public string Version { get; }
    public long MonotonicSequence { get; }
    public string State { get; }
    public string? LastReasonCode { get; }
    public string HeaderText { get; }
    public string MetadataText { get; }
    public string AccessibilityName { get; }
}

public sealed partial class UpdatesViewModel : ObservableObject, IAuthStateResettable
{
    private readonly LocalAgentIpcClient _ipcClient;
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyPropertyChangedFor(nameof(LoadingVisibility))]
    [NotifyPropertyChangedFor(nameof(CanPauseSelectedRing))]
    [NotifyPropertyChangedFor(nameof(CanResumeSelectedRing))]
    [NotifyPropertyChangedFor(nameof(CanApproveSelectedComponentRelease))]
    [NotifyPropertyChangedFor(nameof(CanRevokeSelectedComponentRelease))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComponentLifecycleVisibility))]
    [NotifyPropertyChangedFor(nameof(CanPauseSelectedRing))]
    [NotifyPropertyChangedFor(nameof(CanResumeSelectedRing))]
    [NotifyPropertyChangedFor(nameof(CanApproveSelectedComponentRelease))]
    [NotifyPropertyChangedFor(nameof(CanRevokeSelectedComponentRelease))]
    public partial bool CanManageComponentLifecycle { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApproveSelectedComponentRelease))]
    [NotifyPropertyChangedFor(nameof(CanRevokeSelectedComponentRelease))]
    public partial ComponentReleaseItemViewModel? SelectedComponentRelease { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPauseSelectedRing))]
    [NotifyPropertyChangedFor(nameof(CanResumeSelectedRing))]
    public partial UpdateRingItemViewModel? SelectedUpdateRing { get; set; }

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
    public partial string LifecycleStatusText { get; set; } = "Checking signed component lifecycle...";

    [ObservableProperty]
    public partial Visibility EmptyReleasesVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyRingsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyAttemptsVisibility { get; set; } = Visibility.Visible;

    public ObservableCollection<ComponentReleaseItemViewModel> ComponentReleases { get; } = [];
    public ObservableCollection<UpdateRingItemViewModel> UpdateRings { get; } = [];
    public ObservableCollection<ComponentRolloutAttemptItemViewModel> ComponentRolloutAttempts { get; } = [];

    public bool IsNotBusy => !IsBusy;

    // Skeleton only until the first load completes; later refreshes keep the current content on screen
    // instead of inserting the skeleton above it (which shifted the layout and read as flashing).
    private bool _hasCompletedInitialLoad;
    private bool IsInitialLoad => IsBusy && !_hasCompletedInitialLoad;
    public Visibility LoadingVisibility => IsInitialLoad ? Visibility.Visible : Visibility.Collapsed;

    public bool ReduceMotion => AppThemeService.IsReducedMotionEffective(App.Settings);

    public Visibility ComponentLifecycleVisibility =>
        CanManageComponentLifecycle ? Visibility.Visible : Visibility.Collapsed;

    public bool CanPauseSelectedRing =>
        !IsBusy &&
        CanManageComponentLifecycle &&
        SelectedUpdateRing is { IsPaused: false };

    public bool CanResumeSelectedRing =>
        !IsBusy &&
        CanManageComponentLifecycle &&
        SelectedUpdateRing is { IsPaused: true };

    public bool CanApproveSelectedComponentRelease =>
        !IsBusy &&
        CanManageComponentLifecycle &&
        SelectedComponentRelease is { CanApprove: true };

    public bool CanRevokeSelectedComponentRelease =>
        !IsBusy &&
        CanManageComponentLifecycle &&
        SelectedComponentRelease is { CanRevoke: true };

    public void ClearSensitiveState()
    {
        CanManageComponentLifecycle = false;
        ClearLifecycleCollections();
        SelectedComponentRelease = null;
        SelectedUpdateRing = null;
        OnPropertyChanged(nameof(SignedInAccountSummary));
    }

    public string SignedInAccountSummary => _mainViewModel.CurrentUser is { } user
        ? $"Signed in: {user.DisplayName} ({user.UserSid})"
        : "Local IPC works even when central server is offline";

    public UpdatesViewModel(
        LocalAgentIpcClient ipcClient,
        HiveApiClient apiClient,
        MainViewModel mainViewModel)
    {
        _ipcClient = ipcClient;
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
    }

    partial void OnIsBusyChanged(bool value)
    {
        if (!value)
        {
            _hasCompletedInitialLoad = true;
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
            UpdateRoleCapabilities();

            await (CanManageComponentLifecycle
                ? LoadComponentLifecycleAsync()
                : ResetNonAdminLifecycleAsync());

            LastRefreshedLocalText = $"Updated {DateTimeOffset.Now:g}";
            OnPropertyChanged(nameof(SignedInAccountSummary));
        }
        finally
        {
            IsBusy = false;
        }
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

        CanManageComponentLifecycle = roles.Any(r =>
            r is HiveRole.Administrator or HiveRole.SoftwareAdmin or HiveRole.SoftwareApprover);
        CanPublishHiveUpdate = roles.Contains(HiveRole.Administrator);
    }

    /// <summary>Administrators publish new Hive versions (app + agent) to every enrolled PC.</summary>
    [ObservableProperty]
    public partial bool CanPublishHiveUpdate { get; set; }

    public Microsoft.UI.Xaml.Visibility PublishHiveUpdateVisibility =>
        CanPublishHiveUpdate ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnCanPublishHiveUpdateChanged(bool value) => OnPropertyChanged(nameof(PublishHiveUpdateVisibility));

    public Task<ApiResult<HiveUpdateFeedDto>> GetHiveUpdateFeedAsync() => _apiClient.GetHiveUpdateFeedAsync();

    /// <summary>
    /// Publishes a Velopack release folder (from scripts/package-installer.ps1): the full package, then the feed that
    /// points at it. PCs pick it up on their next update check and install it when Hive is quiet.
    /// </summary>
    public async Task<string?> PublishHiveUpdateAsync(string packagePath, string feedPath, IProgress<(string Step, double Fraction)> progress, CancellationToken ct)
    {
        using var busy = AppActivity.Busy();
        var total = Math.Max(1, new FileInfo(packagePath).Length);
        var packageResult = await _apiClient.PutHiveUpdateFileAsync(
            packagePath,
            new Progress<long>(sent => progress.Report(($"Uploading {Path.GetFileName(packagePath)}", sent / (double)total))),
            ct);
        if (!packageResult.IsSuccess)
        {
            return packageResult.ErrorMessage ?? "The package upload failed.";
        }

        progress.Report(("Publishing the release", 1));
        var feedResult = await _apiClient.PutHiveUpdateFileAsync(feedPath, null, ct);
        return feedResult.IsSuccess ? null : feedResult.ErrorMessage ?? "Publishing the release failed.";
    }

    private Task ResetNonAdminLifecycleAsync()
    {
        ClearLifecycleCollections();
        LifecycleStatusText = "Component lifecycle controls restricted to Administrators and Software Admins.";
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task PauseSelectedRingAsync()
    {
        if (SelectedUpdateRing is null || !CanManageComponentLifecycle)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _apiClient.PauseUpdateRingAsync(SelectedUpdateRing.RingId);
            if (!res.IsSuccess)
            {
                SetFeedback(InfoBarSeverity.Error, "Pause Ring Failed", res.ErrorMessage ?? "Unable to pause update ring.");
                return;
            }

            await LoadComponentLifecycleAsync();
            SetFeedback(InfoBarSeverity.Success, "Update Ring Paused", $"Paused {SelectedUpdateRing?.HeaderText ?? "ring"}.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ResumeSelectedRingAsync()
    {
        if (SelectedUpdateRing is null || !CanManageComponentLifecycle)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _apiClient.ResumeUpdateRingAsync(SelectedUpdateRing.RingId);
            if (!res.IsSuccess)
            {
                SetFeedback(InfoBarSeverity.Error, "Resume Ring Failed", res.ErrorMessage ?? "Unable to resume update ring.");
                return;
            }

            await LoadComponentLifecycleAsync();
            SetFeedback(InfoBarSeverity.Success, "Update Ring Resumed", $"Resumed {SelectedUpdateRing?.HeaderText ?? "ring"}.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApproveSelectedComponentReleaseAsync()
    {
        if (SelectedComponentRelease is null || !CanManageComponentLifecycle)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _apiClient.ApproveComponentReleaseAsync(SelectedComponentRelease.ReleaseId);
            if (!res.IsSuccess)
            {
                SetFeedback(InfoBarSeverity.Error, "Approve Component Release Failed", res.ErrorMessage ?? "Unable to approve release.");
                return;
            }

            await LoadComponentLifecycleAsync();
            SetFeedback(InfoBarSeverity.Success, "Component Release Approved", $"Approved {SelectedComponentRelease?.HeaderText ?? "release"}.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task RevokeSelectedComponentReleaseWithReasonAsync(string reason)
    {
        if (SelectedComponentRelease is null || !CanManageComponentLifecycle || string.IsNullOrWhiteSpace(reason))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _apiClient.RevokeComponentReleaseAsync(SelectedComponentRelease.ReleaseId, reason.Trim());
            if (!res.IsSuccess)
            {
                SetFeedback(InfoBarSeverity.Error, "Revoke Component Release Failed", res.ErrorMessage ?? "Unable to revoke release.");
                return;
            }

            await LoadComponentLifecycleAsync();
            SetFeedback(InfoBarSeverity.Success, "Component Release Revoked", $"Revoked {SelectedComponentRelease?.HeaderText ?? "release"}.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadComponentLifecycleAsync()
    {
        if (!_mainViewModel.IsSignedIn && !_apiClient.HasStoredSession)
        {
            ClearLifecycleCollections();
            LifecycleStatusText = "Sign in to load signed component releases, update rings, and rollout attempts. Local protection lock remains active.";
            return;
        }

        try
        {
            var releasesTask = _apiClient.GetComponentReleasesAsync();
            var ringsTask = _apiClient.GetUpdateRingsAsync();
            var attemptsTask = _apiClient.GetComponentRolloutAttemptsAsync();

            await Task.WhenAll(releasesTask, ringsTask, attemptsTask);

            var releasesResult = releasesTask.Result;
            var ringsResult = ringsTask.Result;
            var attemptsResult = attemptsTask.Result;

            UpdateCollection(
                ComponentReleases,
                releasesResult.IsSuccess && releasesResult.Value is not null
                    ? releasesResult.Value
                        .OrderByDescending(r => r.MonotonicSequence)
                        .ThenByDescending(r => r.CreatedAtUtc)
                        .Select(r => new ComponentReleaseItemViewModel(r))
                    : []);

            UpdateCollection(
                UpdateRings,
                ringsResult.IsSuccess && ringsResult.Value is not null
                    ? ringsResult.Value
                        .OrderBy(r => r.SiteId, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(r => new UpdateRingItemViewModel(r))
                    : []);

            UpdateCollection(
                ComponentRolloutAttempts,
                attemptsResult.IsSuccess && attemptsResult.Value is not null
                    ? attemptsResult.Value
                        .OrderByDescending(a => a.UpdatedAtUtc)
                        .Take(25)
                        .Select(a => new ComponentRolloutAttemptItemViewModel(a))
                    : []);

            UpdateEmptyVisibilities();

            LifecycleStatusText = BuildLifecycleStatusSummary(releasesResult, ringsResult, attemptsResult);
        }
        catch (Exception)
        {
            ClearLifecycleCollections();
            LifecycleStatusText = "Component lifecycle feed temporarily unavailable. Local protection lock remains active.";
        }
    }

    private string BuildLifecycleStatusSummary(
        ApiResult<IReadOnlyList<ComponentReleaseDto>> releasesResult,
        ApiResult<IReadOnlyList<UpdateRingDto>> ringsResult,
        ApiResult<IReadOnlyList<ComponentUpdateAttemptDto>> attemptsResult)
    {
        if (releasesResult.IsSuccess || ringsResult.IsSuccess || attemptsResult.IsSuccess)
        {
            return $"Loaded {ComponentReleases.Count} release(s), {UpdateRings.Count} ring(s), {ComponentRolloutAttempts.Count} recent attempt(s).";
        }

        var firstFailure = new[]
        {
            releasesResult.ErrorKind,
            ringsResult.ErrorKind,
            attemptsResult.ErrorKind
        }.FirstOrDefault(k => k != ApiErrorKind.None);

        return firstFailure switch
        {
            ApiErrorKind.Unauthorized => "Sign in to view signed component lifecycle state. Local protection lock remains active.",
            ApiErrorKind.Forbidden => "Current role lacks permission for component lifecycle endpoints. Local protection lock remains active.",
            ApiErrorKind.Offline => "Hive server offline — component lifecycle state unavailable. Local protection lock remains active.",
            _ => "Unable to load component lifecycle state from Hive server. Local protection lock remains active."
        };
    }

    private void ClearLifecycleCollections()
    {
        ComponentReleases.Clear();
        UpdateRings.Clear();
        ComponentRolloutAttempts.Clear();
        UpdateEmptyVisibilities();
    }

    private void UpdateEmptyVisibilities()
    {
        EmptyReleasesVisibility = ComponentReleases.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyRingsVisibility = UpdateRings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyAttemptsVisibility = ComponentRolloutAttempts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void UpdateCollection<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    private void SetFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackSeverity = severity;
        FeedbackTitle = title;
        FeedbackMessage = message;
        IsFeedbackOpen = true;
    }
}
