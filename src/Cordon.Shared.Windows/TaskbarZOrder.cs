using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Cordon.Shared.Windows;

/// <summary>
/// Keeps a small always-on-top overlay visible above the Windows taskbar. Clicking or otherwise interacting with
/// the taskbar raises it to the top of the topmost band, which hides overlays that sit on it; re-asserting
/// HWND_TOPMOST after every foreground change puts the overlay back. Topmost shell pop-ups that overlap the overlay
/// (Start menu, notification centre, flyouts) are respected: the overlay is tucked directly beneath them instead.
/// Ported from Cordon Alert's widget behaviour.
/// </summary>
public static class TaskbarZOrder
{
    private static readonly IntPtr HwndTopmost = new(-1);

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const int GwlExStyle = -20;
    private const long WsExTopmost = 0x00000008L;

    public static void Reassert(IntPtr overlay)
    {
        if (overlay == IntPtr.Zero || !NativeMethods.IsWindowVisible(overlay))
        {
            return;
        }

        var foreground = NativeMethods.GetForegroundWindow();
        var flags = SwpNoMove | SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder;

        if (foreground != IntPtr.Zero &&
            foreground != overlay &&
            IsTopmost(foreground) &&
            !IsTaskbarWindow(foreground) &&
            Overlaps(foreground, overlay))
        {
            // A topmost shell surface (Start menu, flyout) covers the overlay's spot: stay underneath it.
            NativeMethods.SetWindowPos(overlay, foreground, 0, 0, 0, 0, flags);
            return;
        }

        NativeMethods.SetWindowPos(overlay, HwndTopmost, 0, 0, 0, 0, flags);
    }

    /// <summary>
    /// True when a taskbar window sits above the overlay in the z-order and overlaps it (i.e. the overlay is hidden).
    /// Cheap enough to poll: only walks the windows above the overlay.
    /// </summary>
    public static bool IsCoveredByTaskbar(IntPtr overlay)
    {
        if (overlay == IntPtr.Zero || !NativeMethods.IsWindowVisible(overlay))
        {
            return false;
        }

        const uint GwHwndPrev = 3;
        var guard = 0;
        for (var h = NativeMethods.GetWindow(overlay, GwHwndPrev); h != IntPtr.Zero && guard < 512; h = NativeMethods.GetWindow(h, GwHwndPrev), guard++)
        {
            if (NativeMethods.IsWindowVisible(h) && IsTaskbarWindow(h) && Overlaps(h, overlay))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Forces a plain borderless popup: strips caption/dialog-frame/system-menu styles and the Windows 11 DWM
    /// border and rounded corners, which otherwise draw a light outline around a transparent overlay.
    /// </summary>
    public static void ApplyBorderlessPopupStyle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        const long WsPopup = unchecked((long)0x80000000L);
        const long WsCaption = 0x00C00000L; // WS_BORDER | WS_DLGFRAME
        const long WsThickFrame = 0x00040000L;
        const long WsSysMenu = 0x00080000L;
        const long WsMinMax = 0x00030000L;
        const long WsExWindowEdge = 0x00000100L;
        const long WsExClientEdge = 0x00000200L;
        const long WsExDlgModalFrame = 0x00000001L;
        const int GwlStyle = -16;

        var style = NativeMethods.GetWindowLongPtrW(hwnd, GwlStyle).ToInt64();
        var desiredStyle = (style & ~(WsCaption | WsThickFrame | WsSysMenu | WsMinMax)) | WsPopup;
        var exStyle = NativeMethods.GetWindowLongPtrW(hwnd, GwlExStyle).ToInt64();
        var desiredEx = exStyle & ~(WsExWindowEdge | WsExClientEdge | WsExDlgModalFrame);

        if (desiredStyle != style || desiredEx != exStyle)
        {
            NativeMethods.SetWindowLongPtrW(hwnd, GwlStyle, new IntPtr(desiredStyle));
            NativeMethods.SetWindowLongPtrW(hwnd, GwlExStyle, new IntPtr(desiredEx));
            const uint SwpFrameChanged = 0x0020;
            const uint SwpNoZOrder = 0x0004;
            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }

        const int DwmwaWindowCornerPreference = 33;
        const int DwmwaBorderColor = 34;
        var doNotRound = 1u;
        NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref doNotRound, sizeof(uint));
        var colorNone = 0xFFFFFFFEu;
        NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref colorNone, sizeof(uint));
    }

    /// <summary>
    /// Makes the primary taskbar the overlay's owner. Windows keeps owned windows above their owner and raises
    /// them together, so interacting with the taskbar can never cover the overlay. Re-applied on each placement
    /// because Explorer restarts create a new taskbar window.
    /// </summary>
    public static void EnsureOwnedByTaskbar(IntPtr overlay)
    {
        if (overlay == IntPtr.Zero)
        {
            return;
        }

        const int GwlpHwndParent = -8;
        var taskbar = NativeMethods.FindWindowW("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero)
        {
            return;
        }

        if (NativeMethods.GetWindowLongPtrW(overlay, GwlpHwndParent) != taskbar)
        {
            NativeMethods.SetWindowLongPtrW(overlay, GwlpHwndParent, taskbar);
        }
    }

    /// <summary>Clips a window's rendering and hit-testing to a rectangle (window coordinates).</summary>
    public static void SetWindowRegion(IntPtr hwnd, int x, int y, int width, int height)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var region = NativeMethods.CreateRectRgn(x, y, x + width, y + height);
        if (region != IntPtr.Zero && NativeMethods.SetWindowRgn(hwnd, region, true) == 0)
        {
            // On success the system owns the region; only free it on failure.
            NativeMethods.DeleteObject(region);
        }
    }

    public static void ClearWindowRegion(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowRgn(hwnd, IntPtr.Zero, true);
        }
    }

    /// <summary>The primary taskbar window, or zero while Explorer is (re)starting.</summary>
    public static IntPtr GetPrimaryTaskbar() => NativeMethods.FindWindowW("Shell_TrayWnd", null);

    public static bool IsTaskbarWindow(IntPtr hwnd)
    {
        var className = GetClassName(hwnd);
        return string.Equals(className, "Shell_TrayWnd", StringComparison.Ordinal) ||
               string.Equals(className, "Shell_SecondaryTrayWnd", StringComparison.Ordinal);
    }

    private static bool IsTopmost(IntPtr hwnd) =>
        (NativeMethods.GetWindowLongPtrW(hwnd, GwlExStyle).ToInt64() & WsExTopmost) != 0;

    private static bool Overlaps(IntPtr a, IntPtr b) =>
        NativeMethods.GetWindowRect(a, out var ra) &&
        NativeMethods.GetWindowRect(b, out var rb) &&
        ra.Left < rb.Right && ra.Right > rb.Left && ra.Top < rb.Bottom && ra.Bottom > rb.Top;

    private static string GetClassName(IntPtr hwnd)
    {
        var buffer = new StringBuilder(64);
        return NativeMethods.GetClassNameW(hwnd, buffer, buffer.Capacity) > 0 ? buffer.ToString() : string.Empty;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    internal static class NativeMethods
    {
        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr value);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        internal static extern IntPtr FindWindowW(string? className, string? windowName);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, [MarshalAs(UnmanagedType.Bool)] bool redraw);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        internal static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeleteObject(IntPtr handle);

        [DllImport("dwmapi.dll", ExactSpelling = true)]
        internal static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint value, int size);

        [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        internal static extern int GetClassNameW(IntPtr hWnd, StringBuilder className, int maxCount);
    }
}

/// <summary>
/// Raises <see cref="ForegroundChanged"/> on the creating (UI) thread whenever another process's window becomes the
/// foreground window, e.g. when the user clicks the taskbar. Requires a message loop on the creating thread.
/// </summary>
public sealed class ForegroundChangeWatcher : IDisposable
{
    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;

    private readonly WinEventProc _callback;
    private IntPtr _hook;

    public ForegroundChangeWatcher()
    {
        // Keep the delegate rooted for the lifetime of the hook.
        _callback = OnWinEvent;
        _hook = SetWinEventHook(
            EventSystemForeground,
            EventSystemForeground,
            IntPtr.Zero,
            _callback,
            0,
            0,
            WinEventOutOfContext | WinEventSkipOwnProcess);
    }

    public event EventHandler<IntPtr>? ForegroundChanged;

    public bool IsActive => _hook != IntPtr.Zero;

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time) =>
        ForegroundChanged?.Invoke(this, hwnd);

    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventProc callback, uint idProcess, uint idThread, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);
}

/// <summary>Reads whether the Windows shell (taskbar) uses the light theme, independent of the app theme.</summary>
public static class TaskbarTheme
{
    public static bool IsLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
        }
        catch
        {
            return false;
        }
    }
}
