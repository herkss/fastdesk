using System.Globalization;
using System.Windows;
using FastDesk.Core;
using FastDesk.UI.Services;

namespace FastDesk.UI;

/// <summary>
/// 화면 고정 (top bar): keeps the canvas at the zoom it has when the box is ticked — 20% stays
/// 20% — until it is unticked. Remembered with its zoom for the next start.
/// </summary>
public partial class MainWindow
{
    private const string ZoomLockKey = "desk.zoom_lock";

    private void InitZoomLock()
    {
        Desk.ZoomChanged += ShowZoom;
        ApplyLook();
        Appearance.Changed += ApplyLook;
        Closed += (_, _) => Appearance.Changed -= ApplyLook;
        Desk.ZoomBlocked += () => Status(L.T("화면 고정 중입니다 — 확대 / 축소하려면 [화면 고정] 체크를 해제하세요."));
        string? saved = null;
        try { saved = _core.Call<string?>("settings.get", new { key = ZoomLockKey }); } catch (CoreException) { }
        if (float.TryParse(saved, NumberStyles.Float, CultureInfo.InvariantCulture, out var z) && z > 0)
        {
            Desk.SetZoom(z);
            Desk.ZoomLocked = true;
        }
        ZoomLockBox.IsChecked = Desk.ZoomLocked;
        UprightBox.IsChecked = AutoUpright;
        ShowZoom();
    }

    /// <summary>The look options from Settings: the 화면 고정 control and the menu icons.</summary>
    private void ApplyLook()
    {
        var look = Appearance.LockStyle switch
        {
            "button" => (Style)FindResource("LockButton"),
            "chip" => (Style)FindResource("LockChip"),
            "check" => (Style)FindResource(typeof(System.Windows.Controls.CheckBox)),
            _ => (Style)FindResource("LockSwitch"),
        };
        ZoomLockBox.Style = look;
        // 바로 세우기 switch beside it: same look (the round chip has no text, so it gets the switch)
        UprightBox.Style = Appearance.LockStyle == "chip" ? (Style)FindResource("LockSwitch") : look;
        if (IsLoaded) ShowTab(_tab);
    }

    private void ShowZoom() => ZoomText.Text = $"{Math.Round(Desk.Zoom * 100)}%";

    private void ZoomLock_Click(object s, RoutedEventArgs e)
    {
        Desk.ZoomLocked = ZoomLockBox.IsChecked == true;
        var value = Desk.ZoomLocked ? Desk.Zoom.ToString(CultureInfo.InvariantCulture) : "";
        try { _core.Do("settings.set", new { key = ZoomLockKey, value }); } catch (CoreException) { }
        Status(Desk.ZoomLocked ? L.F("화면 고정: {0}% 배율로 고정했습니다.", Math.Round(Desk.Zoom * 100)) : L.T("화면 고정을 해제했습니다."));
    }
}
