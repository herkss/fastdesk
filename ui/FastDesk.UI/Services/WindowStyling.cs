using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FastDesk.UI.Services;

/// <summary>
/// Windows 11 polish: rounded window corners and a title bar tinted to the toolbar colour so
/// caption and toolbar read as one unified bar (macOS-style). No-ops on Windows 10.
/// </summary>
public static class WindowStyling
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>COLORREF is 0x00BBGGRR.</summary>
    private static int ColorRef(byte r, byte g, byte b) => r | (g << 8) | (b << 16);

    public static void Apply(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        int round = DWMWCP_ROUND, light = 0;
        int caption = ColorRef(0xF7, 0xF7, 0xF9); // = ToolbarBg
        int border = ColorRef(0xE1, 0xE1, 0xE6);  // = Hairline
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref light, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
    }
}
