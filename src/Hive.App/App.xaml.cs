using Hive.App.Services;
using Hive.App.ViewModels;
using Hive.App.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace Hive.App;

public partial class App : Application
{
    private Window? _mainWindow;
    private static NotificationWidgetWindow? _widgetWindow;
    private static bool _isExitingApplication;

    public static AppSettings Settings { get; } = AppSettings.Load();
    public static HiveApiClient ApiClient { get; } = new(Settings);
    public static HiveSignalRService SignalRService { get; } = new(ApiClient, Settings);
    public static LocalAgentIpcClient LocalAgentIpcClient { get; } = new();
    public static UserNotificationCache NotificationCache { get; } = new();
    public static UserSupportDraftStore SupportDraftStore { get; } = new();
    public static AppToastNotifier ToastNotifier { get; } = new();
    public static MainViewModel MainViewModel { get; } = new(ApiClient, Settings, SignalRService, LocalAgentIpcClient);
    public static OverviewViewModel OverviewViewModel { get; } = new(ApiClient, LocalAgentIpcClient, MainViewModel, Settings);
    public static UsersViewModel UsersViewModel { get; } = new(ApiClient, MainViewModel, Settings);
    public static WorkstationsViewModel WorkstationsViewModel { get; } = new(ApiClient, MainViewModel, Settings);
    public static WorkstationDetailViewModel WorkstationDetailViewModel { get; } = new(ApiClient, MainViewModel, Settings);
    public static ResourcesViewModel ResourcesViewModel { get; } = new(LocalAgentIpcClient, ApiClient, MainViewModel);
    public static AssetsViewModel AssetsViewModel { get; } = new(ApiClient, MainViewModel);
    public static LaboratoryViewModel LaboratoryViewModel { get; } = new(ApiClient, MainViewModel);
    public static SoftwareViewModel SoftwareViewModel { get; } = new(ApiClient, MainViewModel);
    public static SoftwareCentreViewModel SoftwareCentreViewModel { get; } = new(ApiClient, MainViewModel);
    public static QualityViewModel QualityViewModel { get; } = new(ApiClient, MainViewModel);
    public static AuditViewModel AuditViewModel { get; } = new(ApiClient, MainViewModel, LocalAgentIpcClient);
    public static UpdatesViewModel UpdatesViewModel { get; } = new(LocalAgentIpcClient, ApiClient, MainViewModel);
    public static NotificationsViewModel NotificationsViewModel { get; } = new(ApiClient, MainViewModel, NotificationCache, ToastNotifier);
    public static SupportViewModel SupportViewModel { get; } = new(ApiClient, LocalAgentIpcClient, MainViewModel, SupportDraftStore);
    public static SettingsViewModel SettingsViewModel { get; } = new(Settings, MainViewModel, ApiClient, SignalRService, LocalAgentIpcClient);
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        InitializeComponent();
        UnhandledException += App_UnhandledException;

        RegisterResettable(OverviewViewModel);
        RegisterResettable(UsersViewModel);
        RegisterResettable(WorkstationsViewModel);
        RegisterResettable(WorkstationDetailViewModel);
        RegisterResettable(ResourcesViewModel);
        RegisterResettable(AssetsViewModel);
        RegisterResettable(LaboratoryViewModel);
        RegisterResettable(SoftwareViewModel);
        RegisterResettable(SoftwareCentreViewModel);
        RegisterResettable(QualityViewModel);
        RegisterResettable(AuditViewModel);
        RegisterResettable(UpdatesViewModel);
        RegisterResettable(NotificationsViewModel);
        RegisterResettable(SupportViewModel);
        RegisterResettable(SettingsViewModel);

        Settings.PreferencesChanged += (_, _) => ApplyThemePreferences();
        NotificationsViewModel.WidgetStateChanged += (_, _) => SyncWidgetWithViewModel();
        MainViewModel.SiteScopeChanged += (_, _) => HandleSiteScopeChanged();
        MainViewModel.RealtimeStateHintsReceived += (_, _) => HandleRealtimeHints();
    }

    private static void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        WriteCrashLog("WinUI UnhandledException", e.Message, e.Exception);
    }

    private static void CurrentDomain_UnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        WriteCrashLog("AppDomain UnhandledException", (e.ExceptionObject as Exception)?.Message, e.ExceptionObject as Exception);
    }

    private static void WriteCrashLog(string source, string? message, Exception? exception)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CordonHive");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "last-crash.log");
            var content = $"[{DateTimeOffset.UtcNow:O}] {source}\nMessage: {message}\nHResult: 0x{exception?.HResult ?? 0:X8}\nType: {exception?.GetType().FullName}\n{exception}\n";
            File.WriteAllText(logPath, content);
        }
        catch
        {
            // Ignore crash logger I/O errors.
        }
    }

    private static void RegisterResettable(object viewModel)
    {
        if (viewModel is IAuthStateResettable resettable)
        {
            MainViewModel.RegisterResettable(resettable);
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            ToastNotifier.Initialize();
            ToastNotifier.NotificationActivated += ToastNotifier_NotificationActivated;
            ToastNotifier.SoftwareCentreRequested += ToastNotifier_SoftwareCentreRequested;
            AppUpdateCoordinator.Start(LocalAgentIpcClient, ToastNotifier);

            var mainWindow = new MainWindow(MainViewModel);
            _mainWindow = mainWindow;
            MainWindowInstance = mainWindow;
            AppThemeService.ApplyToWindow(mainWindow, Settings.UiPreferences.ThemePreference);
            mainWindow.ApplyBackdropFallback();
            mainWindow.AppWindow.Closing += MainWindow_AppWindowClosing;
            mainWindow.Closed += MainWindow_Closed;
            if (Program.StartInBackground)
            {
                mainWindow.InitializeHidden();
            }
            else
            {
                _mainWindow.Activate();
            }

            try
            {
                EnsureNotificationWidgetVisible();
            }
            catch (Exception ex)
            {
                WriteCrashLog("EnsureNotificationWidgetVisible", ex.Message, ex);
            }
        }
        catch (Exception ex)
        {
            WriteCrashLog("OnLaunched", ex.Message, ex);
            throw;
        }
    }

    public static void ApplyThemePreferences()
    {
        AppThemeService.ApplyToWindow(MainWindowInstance, Settings.UiPreferences.ThemePreference);
        MainWindowInstance?.ApplyBackdropFallback();
        AppThemeService.ApplyToWindow(_widgetWindow, Settings.UiPreferences.ThemePreference);
        SyncWidgetWithViewModel();
    }

    private static void HandleSiteScopeChanged()
    {
        if (!MainViewModel.IsSignedIn || MainWindowInstance is null)
        {
            return;
        }

        if (string.Equals(MainViewModel.SelectedPageKey, MainViewModel.PageKeys.Overview, StringComparison.Ordinal))
        {
            MainWindowInstance.DispatcherQueue.TryEnqueue(async () => await OverviewViewModel.LoadCommand.ExecuteAsync(null));
        }
        else if (string.Equals(MainViewModel.SelectedPageKey, MainViewModel.PageKeys.Workstations, StringComparison.Ordinal))
        {
            var site = MainViewModel.ActiveSiteFilter;
            WorkstationsViewModel.SelectedSiteFilter = string.IsNullOrWhiteSpace(site) ? "All sites" : site;
        }
    }

    private static void HandleRealtimeHints()
    {
        if (!MainViewModel.IsSignedIn || MainWindowInstance is null)
        {
            return;
        }

        MainWindowInstance.DispatcherQueue.TryEnqueue(async () =>
        {
            await NotificationsViewModel.LoadCommand.ExecuteAsync(null);
            if (string.Equals(MainViewModel.SelectedPageKey, MainViewModel.PageKeys.Overview, StringComparison.Ordinal))
            {
                await OverviewViewModel.LoadCommand.ExecuteAsync(null);
            }
            else if (string.Equals(MainViewModel.SelectedPageKey, MainViewModel.PageKeys.Workstations, StringComparison.Ordinal))
            {
                await WorkstationsViewModel.LoadCommand.ExecuteAsync(null);
            }
        });
    }

    public static void ToggleNotificationWidget()
    {
        if (_widgetWindow is not null)
        {
            CloseNotificationWidget();
            return;
        }

        EnsureNotificationWidgetVisible();
    }

    public static void EnsureNotificationWidgetVisible()
    {
        if (_isExitingApplication)
        {
            return;
        }

        if (_widgetWindow is not null)
        {
            SyncWidgetWithViewModel();
            _widgetWindow.ShowAtTaskbar();
            NotificationsViewModel.UpdateWidgetStatusLabel(isOpen: true, _widgetWindow.IsUsingTrayFallback);
            return;
        }

        var widget = new NotificationWidgetWindow();
        widget.SetExperimentalDockingEnabled(Settings.EnableExperimentalTaskbarDocking);
        widget.OpenNotificationsRequested += (_, _) => ActivateMainWindowToNotifications();
        widget.Closed += (_, _) =>
        {
            if (ReferenceEquals(_widgetWindow, widget))
            {
                // Closed without going through CloseNotificationWidget (e.g. torn down by the shell):
                // bring it straight back rather than leaving the user without the widget.
                _widgetWindow = null;
                NotificationsViewModel.UpdateWidgetStatusLabel(isOpen: false, isTrayFallback: false);
                MainWindowInstance?.DispatcherQueue.TryEnqueue(async () =>
                {
                    await Task.Delay(1000);
                    if (!_isExitingApplication && _widgetWindow is null)
                    {
                        EnsureNotificationWidgetVisible();
                    }
                });
            }
        };

        _widgetWindow = widget;
        AppThemeService.ApplyToWindow(widget, Settings.UiPreferences.ThemePreference);
        SyncWidgetWithViewModel();
        widget.ShowAtTaskbar();
        NotificationsViewModel.UpdateWidgetStatusLabel(isOpen: true, widget.IsUsingTrayFallback);
    }

    public static void ExitApplication()
    {
        _isExitingApplication = true;
        CloseNotificationWidget();
        MainWindowInstance?.Close();
    }

    public static void ApplyExperimentalTaskbarDocking(bool enabled)
    {
        if (_widgetWindow is null)
        {
            return;
        }

        _widgetWindow.SetExperimentalDockingEnabled(enabled);
        NotificationsViewModel.UpdateWidgetStatusLabel(isOpen: true, _widgetWindow.IsUsingTrayFallback);
    }

    public static void CloseNotificationWidget()
    {
        var widget = _widgetWindow;
        _widgetWindow = null;
        if (widget is not null)
        {
            widget.Dispose();
        }

        NotificationsViewModel.UpdateWidgetStatusLabel(isOpen: false, isTrayFallback: false);
    }

    private static void SyncWidgetWithViewModel()
    {
        MainViewModel.UnresolvedNotificationCount = NotificationsViewModel.UnresolvedCount;
        MainViewModel.HasNotificationUpdateInProgress = NotificationsViewModel.HasUpdateInProgress;
        MainViewModel.HasNotificationAttention = NotificationsViewModel.HasAttention;
        MainViewModel.HasNotificationUpdateCompleted = NotificationsViewModel.HasUnreadUpdateCompleted;

        if (_widgetWindow is null)
        {
            return;
        }

        _widgetWindow.UpdateStatus(
            NotificationsViewModel.UnresolvedCount,
            NotificationsViewModel.IsStaleOrOffline,
            NotificationsViewModel.IsStaleOrOffline,
            NotificationsViewModel.BuildWidgetPreviewItems(),
            Settings.UiPreferences.HideWidgetWhenZero);
    }

    /// <summary>A second launch (e.g. from the Start menu) was redirected to this instance: bring the window up.</summary>
    public static void ShowMainWindowFromExternalLaunch()
    {
        var mainWindow = MainWindowInstance;
        mainWindow?.DispatcherQueue.TryEnqueue(() =>
        {
            mainWindow.AppWindow.Show(true);
            mainWindow.Activate();
        });
    }

    private static void ActivateMainWindowToNotifications()
    {
        var mainWindow = MainWindowInstance;
        if (mainWindow is null)
        {
            return;
        }

        mainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            mainWindow.AppWindow.Show(true);
            mainWindow.Activate();
            mainWindow.NavigateTo(MainViewModel.PageKeys.Notifications);
        });
    }

    private static void ToastNotifier_NotificationActivated(object? sender, Guid notificationId)
    {
        var mainWindow = MainWindowInstance;
        if (mainWindow is null)
        {
            return;
        }

        mainWindow.DispatcherQueue.TryEnqueue(async () =>
        {
            mainWindow.AppWindow.Show(true);
            mainWindow.Activate();
            if (mainWindow.NavigateTo(MainViewModel.PageKeys.Notifications))
            {
                await NotificationsViewModel.LoadCommand.ExecuteAsync(null);
            }
        });
    }

    /// <summary>"New version available" toasts open Software Centre, where the user can install it.</summary>
    private static void ToastNotifier_SoftwareCentreRequested(object? sender, Guid notificationId)
    {
        var mainWindow = MainWindowInstance;
        if (mainWindow is null)
        {
            return;
        }

        mainWindow.DispatcherQueue.TryEnqueue(() =>
        {
            mainWindow.AppWindow.Show(true);
            mainWindow.Activate();
            if (!mainWindow.NavigateTo(MainViewModel.PageKeys.SoftwareCentre))
            {
                mainWindow.NavigateTo(MainViewModel.PageKeys.Notifications);
            }
        });
    }

    private static void MainWindow_AppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_isExitingApplication)
        {
            return;
        }

        // Keep floating alert widget active when the main window closes.
        args.Cancel = true;
        EnsureNotificationWidgetVisible();
        sender.Hide();
    }

    private static async void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _isExitingApplication = true;
        CloseNotificationWidget();
        ToastNotifier.NotificationActivated -= ToastNotifier_NotificationActivated;
        ToastNotifier.SoftwareCentreRequested -= ToastNotifier_SoftwareCentreRequested;
        ToastNotifier.Unregister();
        await SignalRService.DisposeAsync();
    }
}
