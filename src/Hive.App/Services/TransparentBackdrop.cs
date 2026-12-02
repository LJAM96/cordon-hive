using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Hive.App.Services;

/// <summary>
/// A fully transparent window backdrop, so a borderless window shows only its XAML content (used by the taskbar
/// notification widget for a background-free glyph button, matching Cordon Alert).
/// A transparent system-backdrop brush alone renders black: DWM must also be told to honour per-pixel alpha
/// (frame extended into the client area + blur-behind with an empty region) and the classic GDI background must
/// never be erased to an opaque colour. Approach follows WinUIEx's TransparentTintBackdrop. The Windows 11 window
/// border and rounded corners are also disabled so no outline is drawn around the content.
/// </summary>
public sealed partial class TransparentBackdrop : SystemBackdrop
{
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmDwmCompositionChanged = 0x031E;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpDoNotRound = 1;
    private const uint DwmwaColorNone = 0xFFFFFFFE;
    private const uint DwmBbEnable = 0x1;
    private const uint DwmBbBlurRegion = 0x2;

    private static object? _dispatcherQueueController;
    private static readonly IntPtr BlackBrush = CreateSolidBrush(0);

    private Windows.UI.Composition.Compositor? _compositor;
    private Windows.UI.Composition.CompositionColorBrush? _brush;
    private SubclassProc? _subclassProc;
    private IntPtr _hwnd;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        _hwnd = (IntPtr)(long)xamlRoot.ContentIslandEnvironment.AppWindowId.Value;
        if (_hwnd != IntPtr.Zero)
        {
            _subclassProc ??= WindowSubclassProc;
            SetWindowSubclass(_hwnd, _subclassProc, 1, IntPtr.Zero);
            ConfigureDwm(_hwnd);
        }

        base.OnTargetConnected(connectedTarget, xamlRoot);
        EnsureSystemDispatcherQueue();
        _compositor ??= new Windows.UI.Composition.Compositor();
        _brush ??= _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        connectedTarget.SystemBackdrop = _brush;

        if (_hwnd != IntPtr.Zero)
        {
            var hdc = GetDC(_hwnd);
            if (hdc != IntPtr.Zero)
            {
                ClearBackground(_hwnd, hdc);
                ReleaseDC(_hwnd, hdc);
            }
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        disconnectedTarget.SystemBackdrop = null;
        if (_hwnd != IntPtr.Zero && _subclassProc is not null)
        {
            RemoveWindowSubclass(_hwnd, _subclassProc, 1);
        }

        base.OnTargetDisconnected(disconnectedTarget);
    }

    private static void ConfigureDwm(IntPtr hwnd)
    {
        var margins = new Margins();
        DwmExtendFrameIntoClientArea(hwnd, ref margins);

        var region = CreateRectRgn(-2, -2, -1, -1);
        var blur = new DwmBlurBehind
        {
            dwFlags = DwmBbEnable | DwmBbBlurRegion,
            fEnable = true,
            hRgnBlur = region
        };
        DwmEnableBlurBehindWindow(hwnd, ref blur);
        DeleteObject(region);

        var corner = DwmwcpDoNotRound;
        DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));
        var border = DwmwaColorNone;
        DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(uint));
    }

    private static void ClearBackground(IntPtr hwnd, IntPtr hdc)
    {
        if (GetClientRect(hwnd, out var rect))
        {
            // GDI black has zero alpha in the DWM blur-behind surface, i.e. fully transparent.
            FillRect(hdc, ref rect, BlackBrush);
        }
    }

    private IntPtr WindowSubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr refData)
    {
        switch (msg)
        {
            case WmEraseBkgnd:
                ClearBackground(hwnd, wParam);
                return 1;
            case WmDwmCompositionChanged:
                ConfigureDwm(hwnd);
                return IntPtr.Zero;
            default:
                return DefSubclassProc(hwnd, msg, wParam, lParam);
        }
    }

    private static void EnsureSystemDispatcherQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() is not null || _dispatcherQueueController is not null)
        {
            return;
        }

        var options = new DispatcherQueueOptions
        {
            dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
            threadType = 2, // DQTYPE_THREAD_CURRENT
            apartmentType = 2 // DQTAT_COM_STA
        };

        if (CreateDispatcherQueueController(options, out var controller) == 0 && controller != IntPtr.Zero)
        {
            // Keep the controller alive for the lifetime of the UI thread.
            _dispatcherQueueController = WinRT.MarshalInspectable<object>.FromAbi(controller);
        }
    }

    private delegate IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr refData);

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int dwSize;
        public int threadType;
        public int apartmentType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left, Right, Top, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmBlurBehind
    {
        public uint dwFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fEnable;
        public IntPtr hRgnBlur;
        [MarshalAs(UnmanagedType.Bool)] public bool fTransitionOnMaximized;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr dispatcherQueueController);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref DwmBlurBehind blurBehind);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint value, int size);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref Rect rect, IntPtr brush);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc proc, UIntPtr id, IntPtr refData);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc proc, UIntPtr id);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
