using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace FastDesk.UI.Services;

/// <summary>
/// Windows 11 polish: rounded window corners and a title bar tinted to the current theme's
/// toolbar colour so caption and toolbar read as one unified bar. Dark themes also switch the
/// caption buttons to dark mode. No-ops where DWM doesn't support an attribute.
/// </summary>
public static class WindowStyling
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>COLORREF is 0x00BBGGRR.</summary>
    private static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    private static ImageSource? _icon;

    /// <summary>The FastDesk program icon (title bar, taskbar, Alt+Tab).</summary>
    public static ImageSource AppIcon => _icon ??= LoadIcon();

    private static ImageSource LoadIcon()
    {
        var img = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/fastdesk.ico"));
        img.Freeze();
        return img;
    }

    public static void Apply(Window w)
    {
        try { w.Icon ??= AppIcon; } catch (Exception) { }
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        var t = Themes.Current;
        int round = DWMWCP_ROUND, dark = t.Dark ? 1 : 0;
        int caption = ColorRef(t.ToolbarBg);
        int border = ColorRef(t.Hairline);
        int text = ColorRef(t.TextPrimary);
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
    }
}
