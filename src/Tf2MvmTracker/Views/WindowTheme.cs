using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Tf2MvmTracker.Views;

/// <summary>Presentation-only helper: asks DWM for a dark, warm-charcoal caption to match the MvM theme.</summary>
internal static class WindowTheme
{
    private const int UseImmersiveDarkMode = 20;
    private const int BorderColor = 34;
    private const int CaptionColor = 35;
    private const int TextColor = 36;

    // COLORREF is 0x00BBGGRR.
    private const int Caption = 0x000F1417; // #17140F
    private const int Text = 0x00E0ECF3;    // #F3ECE0
    private const int Border = 0x00373F4A;  // #4A3F37

    internal static void Apply(Window window) => window.SourceInitialized += (_, _) =>
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0)
            return;
        Set(handle, UseImmersiveDarkMode, 1);
        Set(handle, CaptionColor, Caption);
        Set(handle, TextColor, Text);
        Set(handle, BorderColor, Border);
    };

    private static void Set(nint handle, int attribute, int value)
    {
        try { _ = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int)); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
