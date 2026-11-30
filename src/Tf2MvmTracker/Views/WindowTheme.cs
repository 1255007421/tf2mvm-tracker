using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Tf2MvmTracker.Views;

internal static class WindowTheme
{
    private const int UseImmersiveDarkMode = 20;
    private const int BorderColor = 34;
    private const int CaptionColor = 35;
    private const int TextColor = 36;

    private static bool _isDark = true;

    internal static void Apply(Window window)
    {
        window.SourceInitialized += (_, _) => ApplyNow(window, _isDark);
        ApplyNow(window, _isDark);
    }

    internal static void UpdateOpenWindows(Application application, bool isDark)
    {
        _isDark = isDark;
        foreach (Window window in application.Windows)
            ApplyNow(window, isDark);
    }

    internal static void ApplyNow(Window window, bool isDark)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0)
            return;
        Set(handle, UseImmersiveDarkMode, isDark ? 1 : 0);
        // COLORREF stores colors as 0x00BBGGRR.
        Set(handle, CaptionColor, isDark ? 0x000F1417 : 0x00EAF1F4);
        Set(handle, TextColor, isDark ? 0x00E0ECF3 : 0x0013191E);
        Set(handle, BorderColor, isDark ? 0x00373F4A : 0x00C2CFD8);
    }

    private static void Set(nint handle, int attribute, int value)
    {
        try { _ = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int)); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
