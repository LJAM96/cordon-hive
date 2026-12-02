using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Deployments;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public sealed class ApplicableUpdateItemViewModel
{
    public ApplicableUpdateItemViewModel(DeploymentJobDto job, DeploymentTargetDto target)
    {
        JobId = job.JobId;
        ProductName = job.ProductName;
        Version = job.Version;
        Hostname = target.Hostname;
        State = target.State;
        IsPendingReboot = string.Equals(target.State, nameof(DeploymentState.PendingReboot), StringComparison.OrdinalIgnoreCase);
        ProgressPercent = target.State switch
        {
            nameof(DeploymentState.Pending) => 10.0,
            nameof(DeploymentState.Staged) => 30.0,
            nameof(DeploymentState.Downloading) => 50.0,
            nameof(DeploymentState.Installing) => 75.0,
            nameof(DeploymentState.Verifying) => 90.0,
            nameof(DeploymentState.PendingReboot) => 95.0,
            nameof(DeploymentState.Verified) => 100.0,
            _ => 0.0
        };
        HeaderText = $"{job.ProductName} {job.Version} · {target.Hostname}";
        StatusSummaryText = $"{target.State} · {job.Policy} · {(string.IsNullOrWhiteSpace(target.LastMessage) ? target.LastReasonCode ?? "Awaiting safe window" : target.LastMessage)}";
        UpdatedLocalText = $"Updated {target.UpdatedUtc.ToLocalTime():g}";
        AccessibilityName = $"{HeaderText}, {StatusSummaryText}";
    }

    public Guid JobId { get; }
    public string ProductName { get; }
    public string Version { get; }
    public string Hostname { get; }
    public string State { get; }
    public bool IsPendingReboot { get; }
    public double ProgressPercent { get; }
    public string HeaderText { get; }
    public string StatusSummaryText { get; }
    public string UpdatedLocalText { get; }
    public string AccessibilityName { get; }
}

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
    [NotifyCanExecuteChangedFor(nameof(EnableProtectionLockCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisableProtectionLockCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleProtectionLockCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool HasPendingReboot { get; set; }

    [ObservableProperty]
    public partial string ApplicableUpdatesEmptyMessage { get; set; } = "No pending software updates for your workstations.";

    [ObservableProperty]
    public partial Visibility EmptyApplicableUpdatesVisibility { get; set; } = Visibility.Visible;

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
    [NotifyPropertyChangedFor(nameof(CanEnableLock))]
    [NotifyPropertyChangedFor(nameof(CanDisableLock))]
    [NotifyPropertyChangedFor(nameof(CanToggleLock))]
    [NotifyCanExecuteChangedFor(nameof(EnableProtectionLockCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisableProtectionLockCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleProtectionLockCommand))]
    public partial bool IsIpcAvailable { get; set; }

    [ObservableProperty]
    public partial string IpcStatusTitle { get; set; } = "Checking Local Agent IPC...";

    [ObservableProperty]
    public partial string IpcStatusMessage { get; set; } = $"Connecting to {LocalAgentIpcClient.DefaultPipeName}...";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProtectedModeHeadline))]
    [NotifyPropertyChangedFor(nameof(ProtectedModeGlyph))]
    [NotifyPropertyChangedFor(nameof(ToggleActionLabel))]
    [NotifyPropertyChangedFor(nameof(CanEnableLock))]
    [NotifyPropertyChangedFor(nameof(CanDisableLock))]
    [NotifyCanExecuteChangedFor(nameof(EnableProtectionLockCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisableProtectionLockCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleProtectionLockCommand))]
    public partial bool ProtectedModeActive { get; set; }

    [ObservableProperty]
    public partial string ReasonCode { get; set; } = "Unavailable";

    [ObservableProperty]
    public partial string LockedBySid { get; set; } = "None";

    [ObservableProperty]
    public partial string UpdatedUtcDisplay { get; set; } = "Never";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnableLock))]
    [NotifyCanExecuteChangedFor(nameof(EnableProtectionLockCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleProtectionLockCommand))]
    public partial string ReasonCodeInput { get; set; } = "forensic_examination_active";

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

    public ObservableCollection<ApplicableUpdateItemViewModel> MyApplicableUpdates { get; } = [];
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
        MyApplicableUpdates.Clear();
        HasPendingReboot = false;
        EmptyApplicableUpdatesVisibility = Visibility.Visible;
        ApplicableUpdatesEmptyMessage = "Sign in to check applicable workstation software updates.";
        CanManageComponentLifecycle = false;
        ClearLifecycleCollections();
        SelectedComponentRelease = null;
        SelectedUpdateRing = null;
        OnPropertyChanged(nameof(SignedInAccountSummary));
    }

    public bool CanEnableLock =>
        !IsBusy &&
        IsIpcAvailable &&
        !ProtectedModeActive &&
        !string.IsNullOrWhiteSpace(ReasonCodeInput);

    public bool CanDisableLock =>
        !IsBusy &&
        IsIpcAvailable &&
        ProtectedModeActive;

    public bool CanToggleLock =>
        !IsBusy &&
        IsIpcAvailable &&
        (ProtectedModeActive || !string.IsNullOrWhiteSpace(ReasonCodeInput));

    public string ProtectedModeHeadline => !IsIpcAvailable
        ? "UNKNOWN — Fail-Closed (Local Agent Unreachable)"
        : ProtectedModeActive
            ? "ACTIVE — Protected Forensic Work Mode"
            : "INACTIVE — Standard Workload Safety Guard";

    public string ProtectedModeGlyph => !IsIpcAvailable
        ? "\uE7BA"
        : ProtectedModeActive
            ? "\uE72E"
            : "\uE785";

    public string ToggleActionLabel => ProtectedModeActive
        ? "Disable Protection Lock"
        : "Enable Protection Lock";

    public string FailClosedPolicySummary =>
        "Fail-closed deployment guarantee: Software deployments are automatically deferred whenever Protected Forensic Work Mode is active, local protection state is unknown, a protected forensic process is running, system disk free space is below the safety threshold (max of 2 GiB or 3x package size), or no valid server lease exists. Cordon Hive never terminates active forensic workloads and never triggers automatic reboots.";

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

        OnPropertyChanged(nameof(CanEnableLock));
        OnPropertyChanged(nameof(CanDisableLock));
        OnPropertyChanged(nameof(CanToggleLock));
    }

    partial void OnIsIpcAvailableChanged(bool value)
    {
        OnPropertyChanged(nameof(ProtectedModeHeadline));
        OnPropertyChanged(nameof(ProtectedModeGlyph));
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

            var ipcTask = _ipcClient.GetProtectionLockAsync();
            var applicableTask = LoadApplicableUpdatesAsync();
            Task lifecycleTask = CanManageComponentLifecycle
                ? LoadComponentLifecycleAsync()
                : ResetNonAdminLifecycleAsync();

            await Task.WhenAll(ipcTask, applicableTask, lifecycleTask);

            ApplyIpcResult(ipcTask.Result);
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
    }

    private Task ResetNonAdminLifecycleAsync()
    {
        ClearLifecycleCollections();
        LifecycleStatusText = "Component lifecycle controls restricted to Administrators and Software Admins.";
        return Task.CompletedTask;
    }

    private async Task LoadApplicableUpdatesAsync()
    {
        if (!_mainViewModel.IsSignedIn && !_apiClient.HasStoredSession)
        {
            MyApplicableUpdates.Clear();
            HasPendingReboot = false;
            EmptyApplicableUpdatesVisibility = Visibility.Visible;
            ApplicableUpdatesEmptyMessage = "Sign in to inspect pending workstation updates.";
            return;
        }

        try
        {
            var myWorkstationsTask = _apiClient.GetMyWorkstationsAsync();
            var deploymentsTask = _apiClient.GetDeploymentsAsync();
            await Task.WhenAll(myWorkstationsTask, deploymentsTask);

            var ownedIds = new HashSet<Guid>();
            if (myWorkstationsTask.Result.IsSuccess && myWorkstationsTask.Result.Value is not null)
            {
                foreach (var ws in myWorkstationsTask.Result.Value)
                {
                    ownedIds.Add(ws.DeviceId);
                }
            }

            var localMachineName = Environment.MachineName;
            MyApplicableUpdates.Clear();
            if (deploymentsTask.Result.IsSuccess && deploymentsTask.Result.Value is not null)
            {
                foreach (var job in deploymentsTask.Result.Value.OrderByDescending(j => j.CreatedUtc))
                {
                    foreach (var target in job.Targets)
                    {
                        var matchesWorkstation = ownedIds.Contains(target.DeviceId) ||
                                                 string.Equals(target.Hostname, localMachineName, StringComparison.OrdinalIgnoreCase);
                        if (!matchesWorkstation)
                        {
                            continue;
                        }

                        var terminal = string.Equals(target.State, nameof(DeploymentState.Verified), StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(target.State, nameof(DeploymentState.Cancelled), StringComparison.OrdinalIgnoreCase);
                        if (!terminal)
                        {
                            MyApplicableUpdates.Add(new ApplicableUpdateItemViewModel(job, target));
                        }
                    }
                }
            }

            HasPendingReboot = MyApplicableUpdates.Any(u => u.IsPendingReboot);
            EmptyApplicableUpdatesVisibility = MyApplicableUpdates.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ApplicableUpdatesEmptyMessage = MyApplicableUpdates.Count == 0
                ? "No pending software deployments for your assigned or local workstations."
                : string.Empty;
        }
        catch (Exception)
        {
            MyApplicableUpdates.Clear();
            HasPendingReboot = false;
            EmptyApplicableUpdatesVisibility = Visibility.Visible;
            ApplicableUpdatesEmptyMessage = "Unable to query applicable updates right now.";
        }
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

    [RelayCommand(CanExecute = nameof(CanEnableLock))]
    private Task EnableProtectionLockAsync() => SetProtectionLockAsync(enable: true);

    [RelayCommand(CanExecute = nameof(CanDisableLock))]
    private Task DisableProtectionLockAsync() => SetProtectionLockAsync(enable: false);

    [RelayCommand(CanExecute = nameof(CanToggleLock))]
    private Task ToggleProtectionLockAsync() => SetProtectionLockAsync(enable: !ProtectedModeActive);

    public async Task SetProtectionLockAsync(bool enable)
    {
        var effectiveReason = string.IsNullOrWhiteSpace(ReasonCodeInput)
            ? (enable ? "manual_forensic_lock" : "manual_forensic_lock_cleared")
            : ReasonCodeInput.Trim();

        if (enable && string.IsNullOrWhiteSpace(ReasonCodeInput))
        {
            SetFeedback(
                InfoBarSeverity.Warning,
                "Reason Code Required",
                "Enter a reason code before enabling Protected Forensic Work Mode.");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _ipcClient.SetProtectionLockAsync(enable, effectiveReason);
            ApplyIpcResult(result);

            if (!result.IsAvailable || result.Value is null)
            {
                SetFeedback(
                    InfoBarSeverity.Error,
                    "Protection Lock Update Failed",
                    result.StatusMessage);
                return;
            }

            LastRefreshedLocalText = $"Updated {DateTimeOffset.Now:g}";
            SetFeedback(
                InfoBarSeverity.Success,
                result.Value.ProtectedModeActive ? "Protection Lock Enabled" : "Protection Lock Disabled",
                result.Value.ProtectedModeActive
                    ? $"Protected Forensic Work Mode is active ({result.Value.ReasonCode}). Deployments will defer safely without terminating active workloads or rebooting."
                    : $"Protected Forensic Work Mode is inactive ({result.Value.ReasonCode}). Standard Workload Safety Guard checks remain enforced.");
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

    private void ApplyIpcResult(LocalIpcResult<IpcProtectionLockResponse> result)
    {
        if (!result.IsAvailable || result.Value is null)
        {
            IsIpcAvailable = false;
            ProtectedModeActive = false;
            IpcStatusTitle = "Local Agent IPC Unavailable (Fail-Closed)";
            IpcStatusMessage = result.StatusMessage;
            ReasonCode = "protection_state_unknown";
            LockedBySid = "Unavailable";
            UpdatedUtcDisplay = "Unavailable";
            return;
        }

        var state = result.Value;
        IsIpcAvailable = true;
        ProtectedModeActive = state.ProtectedModeActive;
        IpcStatusTitle = "Local Agent Connected (IPC)";
        IpcStatusMessage = $"Connected to {LocalAgentIpcClient.DefaultPipeName}.";
        ReasonCode = string.IsNullOrWhiteSpace(state.ReasonCode) ? "none" : state.ReasonCode;
        LockedBySid = string.IsNullOrWhiteSpace(state.LockedBySid) ? "Not locked" : state.LockedBySid;
        UpdatedUtcDisplay = state.UpdatedUtc is { } updated
            ? $"{updated.ToLocalTime():g} (UTC {updated:u})"
            : "Never";

        if (state.ProtectedModeActive && !string.IsNullOrWhiteSpace(state.ReasonCode))
        {
            ReasonCodeInput = state.ReasonCode;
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
