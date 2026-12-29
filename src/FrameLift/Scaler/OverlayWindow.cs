using System.Runtime.InteropServices;

namespace FrameLift.Scaler;

/// <summary>
/// A borderless window on top of everything that the mouse and keyboard pass straight through, so the game underneath still gets all input.
/// It is hidden from screen capture, so the scaler never films its own output. The window belongs to the thread that made it, and that
/// thread must call <see cref="Pump"/> regularly.
/// </summary>
internal sealed class OverlayWindow : IDisposable
{
    public const int HotkeyId = 0x46A1;      // arbitrary, only needs to be ours
    private const string ClassName = "FrameLiftScalerOverlay";
    private static readonly ScalerNative.WndProc Proc = WindowProc;   // kept in a static so the delegate is never collected
    private static bool _registered;

    public IntPtr Handle { get; private set; }
    public ScreenRect Bounds { get; }
    /// <summary>False when Windows would not hide the window from capture (before Windows 10 2004). The scaler refuses to run then.</summary>
    public bool HiddenFromCapture { get; }
    public bool HotkeyRegistered { get; }
    public bool Visible { get; private set; }
    /// <summary>Set when the hotkey was pressed or the window was told to close.</summary>
    public bool StopRequested { get; private set; }

    public OverlayWindow(ScreenRect bounds, uint hotkeyVirtualKey)
    {
        Bounds = bounds;
        EnsureClass();
        Handle = ScalerNative.CreateWindowEx(
            ScalerNative.WS_EX_TOPMOST | ScalerNative.WS_EX_TOOLWINDOW | ScalerNative.WS_EX_LAYERED | ScalerNative.WS_EX_TRANSPARENT | ScalerNative.WS_EX_NOACTIVATE,
            ClassName, "FrameLift Scaler", ScalerNative.WS_POPUP, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            IntPtr.Zero, IntPtr.Zero, ScalerNative.GetModuleHandle(null), IntPtr.Zero);
        if (Handle == IntPtr.Zero) throw new InvalidOperationException("Could not create the overlay window (error " + Marshal.GetLastWin32Error() + ").");

        // Layered with full opacity: needed for the mouse to pass through, and the picture stays fully solid.
        ScalerNative.SetLayeredWindowAttributes(Handle, 0, 255, ScalerNative.LWA_ALPHA);
        HiddenFromCapture = ScalerNative.SetWindowDisplayAffinity(Handle, ScalerNative.WDA_EXCLUDEFROMCAPTURE);
        HotkeyRegistered = hotkeyVirtualKey != 0 &&
            ScalerNative.RegisterHotKey(Handle, HotkeyId, ScalerNative.MOD_CONTROL | ScalerNative.MOD_ALT | ScalerNative.MOD_NOREPEAT, hotkeyVirtualKey);
    }

    private static void EnsureClass()
    {
        if (_registered) return;
        var wc = new ScalerNative.WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<ScalerNative.WNDCLASSEX>(), lpfnWndProc = Proc, hInstance = ScalerNative.GetModuleHandle(null), lpszClassName = ClassName,
        };
        if (ScalerNative.RegisterClassEx(ref wc) == 0 && Marshal.GetLastWin32Error() != 1410 /* class already exists */)
            throw new InvalidOperationException("Could not register the overlay window class.");
        _registered = true;
    }

    private static IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam) => ScalerNative.DefWindowProc(hwnd, msg, wParam, lParam);

    public void Show(bool visible)
    {
        if (Visible == visible || Handle == IntPtr.Zero) return;
        Visible = visible;
        if (visible)
        {
            ScalerNative.ShowWindow(Handle, ScalerNative.SW_SHOWNOACTIVATE);
            ScalerNative.SetWindowPos(Handle, ScalerNative.HWND_TOPMOST, 0, 0, 0, 0, ScalerNative.SWP_NOMOVE | ScalerNative.SWP_NOSIZE | ScalerNative.SWP_NOACTIVATE);
        }
        else ScalerNative.ShowWindow(Handle, ScalerNative.SW_HIDE);
    }

    /// <summary>Handles the window's messages. Call from the thread that created it, often.</summary>
    public void Pump()
    {
        while (ScalerNative.PeekMessage(out var m, IntPtr.Zero, 0, 0, ScalerNative.PM_REMOVE))
        {
            if (m.message == ScalerNative.WM_HOTKEY && (int)m.wParam == HotkeyId) StopRequested = true;
            if (m.message == ScalerNative.WM_CLOSE) StopRequested = true;
            ScalerNative.TranslateMessage(ref m);
            ScalerNative.DispatchMessage(ref m);
        }
    }

    public void Dispose()
    {
        if (Handle == IntPtr.Zero) return;
        if (HotkeyRegistered) ScalerNative.UnregisterHotKey(Handle, HotkeyId);
        ScalerNative.DestroyWindow(Handle);
        Handle = IntPtr.Zero;
    }
}
