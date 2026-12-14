using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace Hive.App.Services;

/// <summary>
/// Marks work that must not be interrupted by an automatic restart (e.g. uploading an installer).
/// <code>using var _ = AppActivity.Busy();</code>
/// </summary>
public static class AppActivity
{
    private static int _busy;

    public static bool IsBusy => Volatile.Read(ref _busy) > 0;

    public static IDisposable Busy()
    {
        Interlocked.Increment(ref _busy);
        return new Release();
    }

    private sealed class Release : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref _busy);
            }
        }
    }
}

/// <summary>
/// The agent installs Hive updates (as SYSTEM) only while the app is closed, then reopens it on everyone's
/// desktop. When the agent reports a downloaded update, the app closes itself at a quiet moment: not while
/// something long-running is in progress, and only when its window is hidden or the user has been idle.
/// </summary>
public static class AppUpdateCoordinator
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan IdleBeforeRestart = TimeSpan.FromMinutes(5);
    private static DispatcherQueueTimer? _timer;
    private static string? _announcedVersion;

    private const string UpdateToastTag = "hive-update";

    public static void Start(LocalAgentIpcClient ipcClient, AppToastNotifier toastNotifier)
    {
        if (_timer is not null)
        {
            return;
        }

        var queue = DispatcherQueue.GetForCurrentThread();
        if (queue is null)
        {
            return;
        }

        // This launch may be the restart after an update: its "Hive x.y is ready" toast no longer applies.
        toastNotifier.TryRemove(UpdateToastTag);

        _timer = queue.CreateTimer();
        _timer.Interval = CheckInterval;
        _timer.Tick += async (_, _) => await CheckAsync(ipcClient, toastNotifier);
        _timer.Start();
    }

    private static async Task CheckAsync(LocalAgentIpcClient ipcClient, AppToastNotifier toastNotifier)
    {
        try
        {
            var status = await ipcClient.GetStatusAsync();
            var version = status.Value?.PendingAppUpdateVersion;
            if (string.IsNullOrWhiteSpace(version))
            {
                return;
            }

            if (_announcedVersion != version)
            {
                _announcedVersion = version;
                toastNotifier.TryShowLocal(
                    UpdateToastTag,
                    $"Cordon Hive {version} is ready",
                    "Hive will restart briefly to update when you're not using it. Your forensic tools are not affected.");
            }

            if (AppActivity.IsBusy)
            {
                return;
            }

            var windowHidden = App.MainWindowInstance is not { Visible: true };
            if (windowHidden || UserIdleTime() >= IdleBeforeRestart)
            {
                App.ExitApplication();
            }
        }
        catch
        {
            // Never let the update check disturb the app.
        }
    }

    private static TimeSpan UserIdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info)
            ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time))
            : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
}
