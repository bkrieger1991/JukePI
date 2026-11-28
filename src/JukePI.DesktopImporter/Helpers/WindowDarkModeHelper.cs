using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace JukePI.DesktopImporter.Helpers;

/// <summary>
/// Applies Windows 10/11 immersive dark titlebar and custom caption color (#161A23)
/// so the OS window chrome blends seamlessly with the JukePI dark theme.
/// </summary>
public static class WindowDarkModeHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyDarkTitleBar(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            var useDark = 1;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));

            // COLORREF is 0x00BBGGRR -> #161A23 = R:0x16 G:0x1A B:0x23
            var captionColor = 0x00231A16;
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));

            // Text color #F1F5F9 -> R:0xF1 G:0xF5 B:0xF9
            var textColor = 0x00F9F5F1;
            _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textColor, sizeof(int));
        };
    }
}
