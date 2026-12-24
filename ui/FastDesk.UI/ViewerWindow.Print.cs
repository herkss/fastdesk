using System.IO;
using System.Printing;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FastDesk.UI.Services;
using Page = FastDesk.Core.Page;

namespace FastDesk.UI;

/// <summary>
/// 인쇄 (Ctrl+P): the Windows print dialog (printer, copies, all / current / selected / range of
/// pages). Pages print exactly as shown — annotations, masks, rotation, crop, page numbers — each
/// centred on the paper, turned to the paper's orientation and shrunk only when too large.
/// </summary>
public partial class ViewerWindow
{
    /// <summary>Resolution on paper; the page is rendered so it lands at this many dots per inch.</summary>
    private const double PrintDpi = 300;

    private void Print_Click(object s, RoutedEventArgs e) => PrintPages();

    private async void PrintPages()
    {
        if (_pages.Count == 0 || _doc is null) return;
        var selected = PageList.SelectedItems.Cast<PageItem>().OrderBy(i => i.Index).Select(i => i.Page).ToList();
        var dlg = new PrintDialog
        {
            UserPageRangeEnabled = true,
            CurrentPageEnabled = true,
            SelectedPagesEnabled = selected.Count > 1,
            MinPage = 1,
            MaxPage = (uint)_pages.Count,
            PageRange = new PageRange(1, _pages.Count),
        };
        try
        {
            var (cw, ch) = CurrentPage.DisplaySize;
            dlg.PrintTicket.PageOrientation = cw > ch ? PageOrientation.Landscape : PageOrientation.Portrait;
        }
        catch { /* no printer installed: the dialog says so */ }
        if (dlg.ShowDialog() != true) return;

        List<Page> pages = dlg.PageRangeSelection switch
        {
            PageRangeSelection.CurrentPage => [CurrentPage],
            PageRangeSelection.SelectedPages => selected,
            PageRangeSelection.UserPages => _pages
                .Skip(Math.Max(dlg.PageRange.PageFrom, 1) - 1)
                .Take(Math.Max(dlg.PageRange.PageTo, dlg.PageRange.PageFrom) - Math.Max(dlg.PageRange.PageFrom, 1) + 1)
                .ToList(),
            _ => _pages.ToList(),
        };
        if (pages.Count == 0) return;

        var paper = new Size(dlg.PrintableAreaWidth, dlg.PrintableAreaHeight);
        var area = new Rect(paper);
        try
        {
            if (dlg.PrintQueue.GetPrintCapabilities(dlg.PrintTicket).PageImageableArea is { } ia && ia.ExtentWidth > 0 && ia.ExtentHeight > 0)
                area = Rect.Intersect(new Rect(ia.OriginWidth, ia.OriginHeight, ia.ExtentWidth, ia.ExtentHeight), area);
        }
        catch { /* driver without capabilities: whole sheet */ }
        if (area.IsEmpty || area.Width < 1 || area.Height < 1) area = new Rect(paper);

        // Layout of every page on its sheet (in 1/96 in), and the dpi that lands it at PrintDpi.
        var sheets = pages.Select(p =>
        {
            var (w, h) = p.DisplaySize;
            bool turn = Math.Abs(w - h) > 1 && (w > h) != (area.Width > area.Height);
            double pw = (turn ? h : w) * 96 / 72, ph = (turn ? w : h) * 96 / 72;
            double k = Math.Min(1, Math.Min(area.Width / pw, area.Height / ph));
            var box = new Rect(area.X + (area.Width - pw * k) / 2, area.Y + (area.Height - ph * k) / 2, pw * k, ph * k);
            return new PrintSheet(box, turn, Math.Clamp(PrintDpi * k, 72, 600));
        }).ToList();

        var dir = Path.Combine(Path.GetTempPath(), "FastDeskPrint", Guid.NewGuid().ToString("N"));
        Hint.Text = L.F("인쇄 준비 중… ({0}쪽)", pages.Count);
        IsEnabled = false;
        try
        {
            var args = new { doc = _docId, dir, pages = pages.Select((p, i) => new { id = p.Id, dpi = sheets[i].Dpi }).ToArray() };
            var rendered = await Task.Run(() => _core.CallRaw("render.pages_png", args)) as JsonArray;
            for (int i = 0; i < sheets.Count; i++)
                sheets[i].Path = rendered?[i]?["path"]?.GetValue<string>() ?? "";
            dlg.PrintDocument(new SheetPaginator(sheets, paper), DeskFileName(_doc.Name));
            Hint.Text = L.F("인쇄를 보냈습니다: {0}쪽 → {1}", pages.Count, dlg.PrintQueue.FullName);
        }
        catch (Exception ex)
        {
            Hint.Text = "";
            MessageBox.Show(this, ex.Message, L.T("인쇄"));
        }
        finally
        {
            IsEnabled = true;
            try { Directory.Delete(dir, true); } catch { /* still open in the spooler: temp is cleaned later */ }
        }
    }

    private sealed class PrintSheet(Rect box, bool turn, double dpi)
    {
        public Rect Box { get; } = box;
        public bool Turn { get; } = turn;
        public double Dpi { get; } = dpi;
        public string Path { get; set; } = "";
    }

    /// <summary>One sheet per rendered page; each picture is loaded only when its sheet is printed.</summary>
    private sealed class SheetPaginator(List<PrintSheet> sheets, Size paper) : DocumentPaginator
    {
        public override bool IsPageCountValid => true;
        public override int PageCount => sheets.Count;
        public override Size PageSize { get => paper; set { } }
        public override IDocumentPaginatorSource? Source => null;

        public override DocumentPage GetPage(int n)
        {
            var sh = sheets[n];
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(sh.Path);
            bmp.EndInit();
            bmp.Freeze();
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                var b = sh.Box;
                if (sh.Turn)
                {
                    // the picture is upright; turn it a quarter so it fills the sheet the long way
                    var c = new Point(b.X + b.Width / 2, b.Y + b.Height / 2);
                    dc.PushTransform(new RotateTransform(90, c.X, c.Y));
                    dc.DrawImage(bmp, new Rect(c.X - b.Height / 2, c.Y - b.Width / 2, b.Height, b.Width));
                    dc.Pop();
                }
                else dc.DrawImage(bmp, b);
            }
            return new DocumentPage(v, paper, new Rect(paper), new Rect(paper));
        }
    }
}
