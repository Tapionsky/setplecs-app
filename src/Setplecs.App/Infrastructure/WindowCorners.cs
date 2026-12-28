using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Setplecs.App.Infrastructure;

/// <summary>
/// Windows 11 rounded corners for windows with their own frame (WindowStyle=None + WindowChrome),
/// which are otherwise drawn with square corners. On Windows 10 the attribute does not exist and has no effect.
/// </summary>
public static class WindowCorners
{
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Round(Window w)
    {
        void Apply()
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            var pref = DWMWCP_ROUND;
            try { _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int)); } catch { /* without DWM: no rounding */ }
        }
        if (new WindowInteropHelper(w).Handle != IntPtr.Zero) Apply();
        else w.SourceInitialized += (_, _) => Apply();
    }
}
