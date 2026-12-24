using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FastDesk.Core;

namespace FastDesk.UI;

/// <summary>
/// The tool palette at the bottom (선택 / 포스트잇 / 형광펜 …) shows for a moment when the viewer
/// opens, then slides down leaving a small 도구 tab. Bringing the mouse to the bottom edge (or onto
/// the tab) brings it back; 5 seconds after the mouse leaves it hides again. 메뉴 고정 keeps it up.
/// </summary>
public partial class ViewerWindow
{
    private const string PalettePinKey = "viewer.tools_pinned";
    private readonly DispatcherTimer _paletteTimer = new();
    private bool _paletteShown = true;

    private void InitPalette()
    {
        string? saved = null;
        try { saved = _core.Call<string?>("settings.get", new { key = PalettePinKey }); } catch (CoreException) { }
        PalettePin.IsChecked = saved == "1";
        _paletteTimer.Tick += (_, _) =>
        {
            _paletteTimer.Stop();
            // still in use (mouse on it, typing in one of its boxes): try again later
            if (Palette.IsMouseOver || Palette.IsKeyboardFocusWithin) { _paletteTimer.Start(); return; }
            HidePalette();
        };
        Canvas.PreviewMouseMove += (_, e) =>
        {
            if (!_paletteShown && e.GetPosition(Canvas).Y > Canvas.ActualHeight - 28) ShowPalette();
        };
        // first look: visible briefly, then out of the way
        if (PalettePin.IsChecked != true) RestartPaletteTimer(TimeSpan.FromSeconds(2.5));
    }

    private void RestartPaletteTimer(TimeSpan after)
    {
        _paletteTimer.Stop();
        if (PalettePin.IsChecked == true) return;
        _paletteTimer.Interval = after;
        _paletteTimer.Start();
    }

    private void ShowPalette()
    {
        _paletteShown = true;
        PaletteTab.Visibility = Visibility.Collapsed;
        Slide(0);
        RestartPaletteTimer(TimeSpan.FromSeconds(5));
    }

    private void HidePalette()
    {
        if (PalettePin.IsChecked == true) return;
        _paletteShown = false;
        Slide(Palette.ActualHeight + 30);
        PaletteTab.Visibility = Visibility.Visible;
    }

    private void Slide(double y) =>
        PaletteMove.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new DoubleAnimation(y, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

    private void PaletteTab_MouseEnter(object s, MouseEventArgs e) => ShowPalette();

    private void Palette_MouseEnter(object s, MouseEventArgs e) => _paletteTimer.Stop();

    private void Palette_MouseLeave(object s, MouseEventArgs e)
    {
        if (_paletteShown) RestartPaletteTimer(TimeSpan.FromSeconds(5));
    }

    private void PalettePin_Click(object s, RoutedEventArgs e)
    {
        bool pin = PalettePin.IsChecked == true;
        try { _core.Do("settings.set", new { key = PalettePinKey, value = pin ? "1" : "0" }); } catch (CoreException) { }
        if (pin) { _paletteTimer.Stop(); ShowPalette(); }
        else RestartPaletteTimer(TimeSpan.FromSeconds(5));
    }
}
