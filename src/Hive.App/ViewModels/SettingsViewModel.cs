using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cordon.Shared.Windows;
using Cordon.UI.Controls;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml;

namespace Hive.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IAuthStateResettable
{
    private readonly AppSettings _settings;
    private readonly MainViewModel _mainViewModel;
    private readonly HiveApiClient _apiClient;
    private readonly HiveSignalRService _signalR;
    private readonly LocalAgentIpcClient _ipcClient;

    [ObservableProperty]
    public partial int SelectedThemeIndex { get; set; }

    [ObservableProperty]
    public partial int SelectedDensityIndex { get; set; }

    [ObservableProperty]
    public partial bool ReducedMotionEnabled { get; set; }

    [ObservableProperty]
    public partial bool HideWidgetWhenZero { get; set; }

    [ObservableProperty]
    public partial bool ExperimentalTaskbarDocking { get; set; }

    [ObservableProperty]
    public partial double StorageWarningPercent { get; set; } = 80.0;

    [ObservableProperty]
    public partial double StorageCriticalPercent { get; set; } = 90.0;

    [ObservableProperty]
    public partial string ServerBaseUrlInput { get; set; } = AppSettings.DefaultBaseUrl;

    [ObservableProperty]
    public partial string SignalRHealthSummary { get; set; } = "Disconnected";

    [ObservableProperty]
    public partial string LocalAgentIpcHealthSummary { get; set; } = "Not checked";

    [ObservableProperty]
    public partial string TrustBundleSummary { get; set; } = "Unavailable";

    [ObservableProperty]
    public partial string ConnectionStatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AdminPolicyStatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial UiTone IpcTone { get; set; } = UiTone.Neutral;

    [ObservableProperty]
    public partial bool IsAdminOrSupervisor { get; set; }

    public Visibility AdminPolicyVisibility => IsAdminOrSupervisor ? Visibility.Visible : Visibility.Collapsed;

    private bool _suppressSave;

    public SettingsViewModel(
        AppSettings settings,
        MainViewModel mainViewModel,
        HiveApiClient apiClient,
        HiveSignalRService signalR,
        LocalAgentIpcClient ipcClient)
    {
        _settings = settings;
        _mainViewModel = mainViewModel;
        _apiClient = apiClient;
        _signalR = signalR;
        _ipcClient = ipcClient;

        SyncFromSettings();
        _signalR.ConnectionStatusChanged += (_, _) => SignalRHealthSummary = _signalR.ConnectionStatusLabel;
    }

    public void ClearSensitiveState()
    {
        TrustBundleSummary = "Sign in as Administrator or Supervisor to inspect signing trust bundle.";
        AdminPolicyStatusMessage = string.Empty;
        IsAdminOrSupervisor = false;
        OnPropertyChanged(nameof(AdminPolicyVisibility));
    }

    public void SyncFromSettings()
    {
        _suppressSave = true;
        try
        {
            var prefs = _settings.UiPreferences;
            SelectedThemeIndex = prefs.ThemePreference switch
            {
                UiPreferencesSnapshot.ThemeLight => 1,
                UiPreferencesSnapshot.ThemeDark => 2,
                _ => 0
            };
            SelectedDensityIndex = string.Equals(prefs.UiDensity, UiPreferencesSnapshot.DensityCompact, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            ReducedMotionEnabled = prefs.ReducedMotion;
            HideWidgetWhenZero = prefs.HideWidgetWhenZero;
            ExperimentalTaskbarDocking = _settings.EnableExperimentalTaskbarDocking;
            StorageWarningPercent = prefs.StorageWarningPercent;
            StorageCriticalPercent = prefs.StorageCriticalPercent;
            ServerBaseUrlInput = _settings.BaseUrl;
            SignalRHealthSummary = _signalR.ConnectionStatusLabel;
        }
        finally
        {
            _suppressSave = false;
        }
    }

    partial void OnSelectedThemeIndexChanged(int value) => PersistUiPreferences();
    partial void OnSelectedDensityIndexChanged(int value) => PersistUiPreferences();
    partial void OnReducedMotionEnabledChanged(bool value) => PersistUiPreferences();
    partial void OnHideWidgetWhenZeroChanged(bool value) => PersistUiPreferences();

    partial void OnExperimentalTaskbarDockingChanged(bool value)
    {
        if (_suppressSave)
        {
            return;
        }

        _settings.EnableExperimentalTaskbarDocking = value;
        _settings.Save();
        App.ApplyExperimentalTaskbarDocking(value);
    }

    [RelayCommand]
    public async Task RefreshHealthAndPolicyAsync()
    {
        SignalRHealthSummary = _signalR.ConnectionStatusLabel;
        var ipcRes = await _ipcClient.GetStatusAsync();
        if (ipcRes.IsAvailable && ipcRes.Value is { } val)
        {
            IpcTone = val.ProtectedModeActive ? UiTone.Warning : UiTone.Healthy;
            LocalAgentIpcHealthSummary = $"{val.ConnectivityState} · Policy rev {val.PolicyRevision} · Queue {val.PendingQueueCount}";
        }
        else
        {
            IpcTone = UiTone.Warning;
            LocalAgentIpcHealthSummary = ipcRes.StatusMessage;
        }

        IsAdminOrSupervisor = _mainViewModel.HasSupervisorScope;
        OnPropertyChanged(nameof(AdminPolicyVisibility));

        if (_mainViewModel.IsSignedIn && IsAdminOrSupervisor)
        {
            var trustRes = await _apiClient.GetTrustBundleAsync();
            if (trustRes.IsSuccess && trustRes.Value is { } tb)
            {
                TrustBundleSummary = $"Version {tb.BundleVersion} · {tb.TrustedPublicKeyPems.Count} trusted key(s) · {tb.RevokedKeyIds.Count} revoked · expires {tb.ExpiresAtUtc.ToLocalTime():d}";
            }
            else
            {
                TrustBundleSummary = trustRes.ErrorMessage ?? "Trust bundle unavailable.";
            }
        }
        else
        {
            TrustBundleSummary = "Requires authenticated Supervisor or Administrator scope.";
        }
    }

    [RelayCommand]
    private void SaveAdminThresholds()
    {
        PersistUiPreferences();
        AdminPolicyStatusMessage = $"Saved fleet thresholds: Warning ≥ {_settings.UiPreferences.StorageWarningPercent:0}%, Critical ≥ {_settings.UiPreferences.StorageCriticalPercent:0}%.";
    }

    private void PersistUiPreferences()
    {
        if (_suppressSave)
        {
            return;
        }

        var theme = SelectedThemeIndex switch
        {
            1 => UiPreferencesSnapshot.ThemeLight,
            2 => UiPreferencesSnapshot.ThemeDark,
            _ => UiPreferencesSnapshot.ThemeSystem
        };
        var density = SelectedDensityIndex == 1
            ? UiPreferencesSnapshot.DensityCompact
            : UiPreferencesSnapshot.DensityStandard;

        _settings.UpdateUiPreferences(_settings.UiPreferences with
        {
            ThemePreference = theme,
            UiDensity = density,
            ReducedMotion = ReducedMotionEnabled,
            HideWidgetWhenZero = HideWidgetWhenZero,
            StorageWarningPercent = StorageWarningPercent,
            StorageCriticalPercent = StorageCriticalPercent
        });
        _settings.Save();
    }
}
