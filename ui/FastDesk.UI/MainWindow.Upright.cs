using System.Windows;
using FastDesk.Core;
using FastDesk.UI.Services;

namespace FastDesk.UI;

/// <summary>
/// 바로 세우기: after unbinding or splitting, every page is turned so its content reads upright —
/// from the PDF text layer where there is one, otherwise (scans) by trying Windows OCR four ways.
/// Settings → 일반 can switch it off.
/// </summary>
public partial class MainWindow
{
    private const string AutoUprightKey = "desk.auto_upright";

    private bool AutoUpright
    {
        get
        {
            try { return _core.Call<string?>("settings.get", new { key = AutoUprightKey }) != "0"; }
            catch (CoreException) { return true; }
        }
    }

    /// <summary>Ribbon 홈 → 묶음 → 자동 바로 세우기: switch the automatic check on / off.</summary>
    private void ToggleAutoUpright_Click(object s, RoutedEventArgs e)
    {
        bool on = !AutoUpright;
        try { _core.Do("settings.set", new { key = AutoUprightKey, value = on ? "1" : "0" }); } catch (CoreException) { }
        ShowTab(_tab);
        Status(on ? L.T("자동 바로 세우기를 켰습니다 — 묶음을 풀거나 분할하면 페이지를 바로 세웁니다.")
                  : L.T("자동 바로 세우기를 껐습니다 — 필요할 때 카드 우클릭 → 내용 바로 세우기를 쓰세요."));
    }

    /// <summary>Card menu → 내용 바로 세우기: the same check on demand.</summary>
    private void Upright_Click(object s, RoutedEventArgs e) => TurnUpright(SelectedIds(), always: true);

    private async void TurnUpright(IReadOnlyCollection<long> docIds, bool always = false)
    {
        if (docIds.Count == 0 || !always && !AutoUpright) return;
        int unsure = 0;
        string ocrInfo = "";
        int turned = 0;
        // the desk stays locked while pages are checked, so nothing changes under the job
        var busy = new UprightProgressWindow(this) { Message = L.T("페이지 방향을 확인하고 있습니다…") };
        busy.Start();
        try
        {
            var r = await _core.CallAsync<UprightResult>("pages.upright", new { ids = docIds });
            turned += r.Rotated;
            if (r.Unknown.Count > 0)
            {
                Status(L.F("페이지 방향 확인 중… ({0}장)", r.Unknown.Count));
                var check = r.Unknown.Take(60).ToList();
                var progress = new Progress<int>(n => busy.Message = L.F("스캔 페이지를 읽어 방향을 확인하는 중… ({0} / {1})", n, check.Count));
                var scan = await WindowsOcr.DetectTurnsAsync(_core, check, progress);
                var found = scan?.Found;
                if (scan is null)
                {
                    Status(L.T("이 PC에 Windows OCR 언어가 없어 스캔 페이지의 방향은 판단하지 못했습니다 (설정 → 시간 및 언어 → 언어에서 일본어/한국어 추가)."), error: true);
                    unsure = r.Unknown.Count;
                }
                else
                {
                    unsure = r.Unknown.Count - scan.Found.Count;
                    ocrInfo = L.F("OCR 언어: {0}", string.Join(", ", scan.Languages))
                        + (scan.Languages.Any(l => l.StartsWith("ja", StringComparison.OrdinalIgnoreCase)) || _core.Status().Ocr ? "" : " — " + L.T("일본어 OCR 엔진이 없어 다른 언어 엔진으로 판단했습니다"))
                        + (scan.Error is { } err ? " — " + err : "");
                }
                var pages = docIds.SelectMany(id => { try { return _core.Pages(id); } catch (CoreException) { return new List<Page>(); } }).ToDictionary(p => p.Id);
                var set = (found ?? new()).Where(f => pages.TryGetValue(f.Page, out var p) && ((p.Rotation % 360) + 360) % 360 != f.Turn)
                    .Select(f => new object[] { f.Page, f.Turn }).ToList();
                if (set.Count > 0)
                {
                    await _core.DoAsync("pages.set_rotations", new { items = set });
                    turned += set.Count;
                }
            }
        }
        catch (Exception ex) { busy.Finish(); Status(ex.Message, error: true); return; }
        busy.Finish();
        if (turned == 0)
        {
            if (unsure == 0) Status(L.T("모든 페이지가 이미 바로 보입니다."));
            else if (always) Status(L.F("{0}장은 방향을 판단하지 못해 그대로 두었습니다 — 필요하면 Ctrl+R / Ctrl+L로 돌려 주세요.", unsure) + (ocrInfo.Length > 0 ? "  (" + ocrInfo + ")" : ""), error: true);
            return;
        }
        ReloadDocs();
        Status(unsure == 0
            ? L.F("내용이 바로 보이도록 {0}장을 돌렸습니다 (Ctrl+Z로 되돌리기)", turned)
            : L.F("내용이 바로 보이도록 {0}장을 돌렸습니다 · {1}장은 방향을 판단하지 못했습니다 (Ctrl+Z로 되돌리기)", turned, unsure) + (ocrInfo.Length > 0 ? "  (" + ocrInfo + ")" : ""));
    }
}
