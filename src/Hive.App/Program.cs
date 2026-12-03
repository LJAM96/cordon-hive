using Hive.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Velopack;

namespace Hive.App;

/// <summary>
/// Custom entry point (DISABLE_XAML_GENERATED_MAIN) so that Velopack's install/update/uninstall hooks run before
/// any WinUI code, and so a second launch (Start menu while the logon autostart copy is running) hands over to
/// the running instance instead of opening a second widget.
/// </summary>
public static class Program
{
    public const string BackgroundArgument = "--background";
    private const string InstanceKey = "CordonHive.App";

    [STAThread]
    private static int Main(string[] args)
    {
        // Must be first: when Velopack launches the app for a hook it runs the callback and exits here.
        VelopackApp.Build()
            .OnAfterInstallFastCallback(_ => MachineProvisioning.OnInstalled(AppContext.BaseDirectory))
            .OnAfterUpdateFastCallback(_ => MachineProvisioning.OnUpdated(AppContext.BaseDirectory))
            .OnBeforeUninstallFastCallback(_ => MachineProvisioning.OnUninstalling())
            .Run();

        WinRT.ComWrappersSupport.InitializeComWrappers();

        var instance = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (!instance.IsCurrent)
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            instance.RedirectActivationToAsync(activation).AsTask().Wait();
            return 0;
        }

        instance.Activated += (_, _) => App.ShowMainWindowFromExternalLaunch();
        StartInBackground = args.Any(a => string.Equals(a, BackgroundArgument, StringComparison.OrdinalIgnoreCase));

        Application.Start(_1 =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });

        return 0;
    }

    /// <summary>Started by the logon autostart entry: show only the taskbar widget, keep the main window hidden.</summary>
    public static bool StartInBackground { get; private set; }
}
