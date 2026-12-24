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

    private async void TurnUpright(IReadOnlyCollection<long> docIds)
    {
        if (docIds.Count == 0 || !AutoUpright) return;
        int turned = 0;
        try
        {
            var r = await _core.CallAsync<UprightResult>("pages.upright", new { ids = docIds });
            turned += r.Rotated;
            if (r.Unknown.Count > 0)
            {
                Status(L.F("페이지 방향 확인 중… ({0}장)", r.Unknown.Count));
                var found = await WindowsOcr.DetectTurnsAsync(_core, r.Unknown.Take(60).ToList());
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
        catch (Exception ex) { Status(ex.Message, error: true); return; }
        if (turned == 0) { Status(L.T("모든 페이지가 이미 바로 보입니다.")); return; }
        ReloadDocs();
        Status(L.F("내용이 바로 보이도록 {0}장을 돌렸습니다 (Ctrl+Z로 되돌리기)", turned));
    }
}
