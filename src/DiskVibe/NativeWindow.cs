using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DiskVibe;

/// <summary>Window frame tweaks via DWM. All calls are best effort; older Windows versions ignore unknown attributes.</summary>
internal static class NativeWindow
{
    private const int DwmwaUseImmersiveDarkMode = 20, DwmwaWindowCornerPreference = 33, DwmwcpRound = 2;

    /// <summary>Matches native title bars and window borders to the app theme, with rounded corners on Windows 11.</summary>
    public static void ApplyTheme(Window window, bool light)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != 0) ApplyTheme(handle, light);
    }

    public static void ApplyTheme(nint hwnd, bool light)
    {
        int dark = light ? 0 : 1, corner = DwmwcpRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));
    }

    /// <summary>Resize frame plus padded border, in physical pixels: how far a maximized window overhangs the monitor.</summary>
    public static double FrameThickness(uint dpi)
    {
        const int SmCxSizeFrame = 32, SmCxPaddedBorder = 92;
        try { return GetSystemMetricsForDpi(SmCxSizeFrame, dpi) + GetSystemMetricsForDpi(SmCxPaddedBorder, dpi); }
        catch (EntryPointNotFoundException) { return 8 * dpi / 96.0; }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);
}
