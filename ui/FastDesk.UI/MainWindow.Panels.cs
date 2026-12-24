using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FastDesk.Core;
using FastDesk.UI.Controls;
using FastDesk.UI.Services;
using Page = FastDesk.Core.Page;

namespace FastDesk.UI;

/// <summary>Preview pane, folder-pane toggle, trash actions, copies and the folder-tree menu.</summary>
public partial class MainWindow
{
    private bool InTrash => _view == ViewKind.Folder && _sys is not null && _folderId == _sys.Trash;

    // ------------------------------------------------------------------ folder pane

    private GridLength _sidebarWidth = new(250);

    private void ToggleSidebar_Click(object s, RoutedEventArgs e) => SetSidebar(Sidebar.Visibility != Visibility.Visible);

    private void SetSidebar(bool show, bool save = true)
    {
        if (!show && SidebarColumn.Width.Value > 0) _sidebarWidth = SidebarColumn.Width;
        Sidebar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SidebarSplitter.Visibility = Sidebar.Visibility;
        SidebarColumn.MinWidth = show ? 180 : 0;
        SidebarColumn.Width = show ? _sidebarWidth : new GridLength(0);
        SplitterColumn.Width = new GridLength(show ? 1 : 0);
        if (save) SetSetting("ui.sidebar", show ? "shown" : "hidden");
    }

    // ------------------------------------------------------------------ preview pane

    private long? _previewDoc;
    private List<Page> _previewPages = new();
    private int _previewIndex;
    private PageNumbering? _previewNumbering;
    private bool _previewInit;

    private bool PreviewOn => PreviewPanel.Visibility == Visibility.Visible;

    private void Preview_Click(object s, RoutedEventArgs e) => SetPreview(!PreviewOn);

    private void SetPreview(bool on)
    {
        if (!_previewInit)
        {
            _previewInit = true;
            PreviewCanvas.Attach(_core, _tiles);
            PreviewCanvas.ReadOnly = true;
            PreviewCanvas.FlipRequested += d => PreviewGo(_previewIndex + d);
            PreviewCanvas.OpenRequested += () => PreviewOpen_Click(this, new RoutedEventArgs());
            PreviewCanvas.PageMenuRequested += _ => ShowPreviewMenu();
        }
        PreviewPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        PreviewSplitter.Visibility = PreviewPanel.Visibility;
        if (on && _previewWidth <= 0)
            _previewWidth = double.TryParse(GetSetting("ui.preview_width"), out var w) ? w : 460;
        PreviewSplitterColumn.Width = new GridLength(on ? 5 : 0);
        PreviewColumn.Width = new GridLength(on ? ClampPreview(_previewWidth) : 0);
        SetSetting("ui.preview", on ? "shown" : "hidden");
        _previewDoc = null;
        if (on) UpdatePreview();
    }

    /// <summary>Follow the desk selection (first selected card). Keeps the page when the same document reloads.</summary>
    private void UpdatePreview(bool force = false)
    {
        if (!PreviewOn) return;
        var d = (_remote is null ? Desk : RemoteDesk).SelectedDocs.FirstOrDefault();
        if (d is null)
        {
            _previewDoc = null;
            _previewPages = new();
            PreviewTitle.Text = L.T("미리보기");
            PreviewPageLabel.Text = "";
            PreviewEmpty.Visibility = Visibility.Visible;
            PreviewCanvas.Visibility = Visibility.Hidden;
            return;
        }
        if (_remote is not null) { RemotePreview(d, force); return; }
        bool same = _previewDoc == d.Id;
        if (same && !force) return;
        try { _previewPages = _core.Pages(d.Id); }
        catch (CoreException) { _previewPages = new(); }
        if (!same) _previewIndex = Desk.ShownPage(d.Id); // the page the card shows
        _previewDoc = d.Id;
        _previewNumbering = d.IsBinder ? null : d.PageNumbering;
        PreviewTitle.Text = d.Name;
        PreviewEmpty.Visibility = _previewPages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewCanvas.Visibility = _previewPages.Count == 0 ? Visibility.Hidden : Visibility.Visible;
        PreviewGo(_previewIndex, refit: !same);
    }

    private void PreviewGo(int i, bool refit = true)
    {
        if (_previewPages.Count == 0) return;
        if (_remote is not null) { RemotePreviewGo(i, refit); return; }
        _previewIndex = Math.Clamp(i, 0, _previewPages.Count - 1);
        var p = _previewPages[_previewIndex];
        List<Annotation> anns;
        try { anns = _core.Annotations(p.Id); }
        catch (CoreException) { anns = new(); }
        PreviewCanvas.Show(p, anns, _previewNumbering, _previewIndex, _previewPages.Count, refit);
        PreviewPageLabel.Text = $"{_previewIndex + 1} / {_previewPages.Count}";
    }

    private double _previewWidth;

    private double ClampPreview(double w) => Math.Clamp(w, 260, Math.Max(260, ActualWidth - 420));

    private void PreviewSplitter_DragDelta(object s, DragDeltaEventArgs e)
    {
        _previewWidth = ClampPreview(PreviewColumn.ActualWidth - e.HorizontalChange);
        PreviewColumn.Width = new GridLength(_previewWidth);
    }

    private void PreviewSplitter_DragCompleted(object s, DragCompletedEventArgs e)
    {
        SetSetting("ui.preview_width", ((int)_previewWidth).ToString());
        PreviewCanvas.FitPage();
    }

    private void PreviewFirst_Click(object s, RoutedEventArgs e) => PreviewGo(0);
    private void PreviewPrev_Click(object s, RoutedEventArgs e) => PreviewGo(_previewIndex - 1);
    private void PreviewNext_Click(object s, RoutedEventArgs e) => PreviewGo(_previewIndex + 1);
    private void PreviewLast_Click(object s, RoutedEventArgs e) => PreviewGo(_previewPages.Count - 1);

    private void PreviewOpen_Click(object s, RoutedEventArgs e)
    {
        // a shared card is not on my desk: its id means nothing here
        if (_remote is not null) { Status(L.T("협업자의 문서는 [내 캔버스로 가져오기] 후에 열고 편집할 수 있습니다."), error: true); return; }
        if (_previewDoc is { } id) OpenViewer(id, _previewIndex);
    }

    private void ShowPreviewMenu()
    {
        var m = new ContextMenu();
        void Item(string h, Action a, bool enabled = true)
        {
            var mi = new MenuItem { Header = L.T(h), IsEnabled = enabled };
            mi.Click += (_, _) => a();
            m.Items.Add(mi);
        }
        Item("뷰어에서 열기", () => PreviewOpen_Click(this, new RoutedEventArgs()));
        m.Items.Add(new Separator());
        Item("이전 페이지", () => PreviewGo(_previewIndex - 1), _previewIndex > 0);
        Item("다음 페이지", () => PreviewGo(_previewIndex + 1), _previewIndex < _previewPages.Count - 1);
        Item("첫 페이지", () => PreviewGo(0));
        Item("마지막 페이지", () => PreviewGo(_previewPages.Count - 1));
        m.Items.Add(new Separator());
        Item("쪽 맞춤", PreviewCanvas.FitPage);
        Item("폭 맞춤", PreviewCanvas.FitWidth);
        m.Items.Add(new Separator());
        Item("미리보기 닫기", () => SetPreview(false));
        m.IsOpen = true;
    }

    // ------------------------------------------------------------------ rename in place

    private TextBox? _renameBox;

    /// <summary>Double-click on a card's name (or F2): edit the name right on the card.</summary>
    private void BeginInlineRename(DeskDocument d, Rect at)
    {
        EndInlineRename(commit: false);
        var box = new TextBox
        {
            Text = d.Name,
            Width = Math.Max(at.Width, 140),
            FontSize = Math.Clamp(11.5 * Desk.Zoom, 11, 18),
            Padding = new Thickness(4, 1, 4, 1),
            TextAlignment = TextAlignment.Center,
            Tag = d.Id,
        };
        Canvas.SetLeft(box, at.X + at.Width / 2 - box.Width / 2);
        Canvas.SetTop(box, at.Y + Math.Max(0, at.Height / 2 - 13));
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { EndInlineRename(commit: true); e.Handled = true; }
            if (e.Key == Key.Escape) { EndInlineRename(commit: false); e.Handled = true; }
        };
        box.LostKeyboardFocus += (_, _) => EndInlineRename(commit: true);
        _renameBox = box;
        DeskOverlay.Children.Add(box);
        box.Focus();
        box.SelectAll();
    }

    private void EndInlineRename(bool commit)
    {
        if (_renameBox is not { } box) return;
        _renameBox = null;
        DeskOverlay.Children.Remove(box);
        var name = box.Text.Trim();
        if (commit && name.Length > 0 && box.Tag is long id && Desk.Find(id)?.Name != name
            && Try(() => _core.Do("docs.rename", new { id, name })))
        {
            ReloadDocs();
            if (_view == ViewKind.Tag || _previewDoc == id) UpdatePreview(force: true);
        }
        Desk.Focus();
    }

    // ------------------------------------------------------------------ clipboard (Ctrl+C / Ctrl+V)

    private const string ClipCards = "FastDesk.Cards";
    private const string ClipSession = "FastDesk.Session";
    private static readonly string Session = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Ctrl+C on the desk: the selection goes to the clipboard as files, so Ctrl+V in Explorer,
    /// on the desktop or in a mail pastes PDFs — PDFs that carry the FastDesk recipe, so pasting
    /// (or dragging) them back into FastDesk gives the editable documents and binders again.
    /// </summary>
    private async void CopyToClipboard_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) { Status(L.T("복사할 항목을 선택하세요.")); return; }
        var root = Path.Combine(Path.GetTempPath(), "FastDeskClipboard");
        try
        {
            // previous clipboard copies are no longer needed once a new copy is made
            foreach (var old in Directory.Exists(root) ? Directory.GetDirectories(root) : Array.Empty<string>())
                if (Directory.GetCreationTimeUtc(old) < DateTime.UtcNow.AddHours(-12)) Directory.Delete(old, true);
        }
        catch (Exception) { }
        var dir = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(dir);
        var files = new List<string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ok = await TryAsync(async () =>
        {
            foreach (var id in ids)
            {
                var stem = ViewerWindow.DeskFileName(_core.Document(id).Name);
                var name = stem;
                for (int n = 2; !used.Add(name); n++) name = $"{stem} ({n})";
                var path = Path.Combine(dir, name + ".pdf");
                await _core.DoAsync("export.pdf_package", new { ids = new[] { id }, path });
                files.Add(path);
            }
        }, L.T("클립보드로 복사하는 중…"));
        if (!ok) return;
        var data = new DataObject();
        var list = new System.Collections.Specialized.StringCollection();
        list.AddRange(files.ToArray());
        data.SetFileDropList(list);
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Copy)));
        data.SetData(ClipCards, string.Join(",", ids));
        data.SetData(ClipSession, Session);
        try { Clipboard.SetDataObject(data, copy: true); }
        catch (Exception ex) { Status(ex.Message, error: true); return; }
        Status(L.F("{0}개 항목을 복사했습니다 — 탐색기 · 바탕화면에 Ctrl+V로 붙여넣을 수 있습니다.", ids.Length));
    }

    /// <summary>
    /// Ctrl+V on the desk: cards copied in this FastDesk are duplicated here (any folder);
    /// files from Explorer are imported — FastDesk PDFs come back editable.
    /// </summary>
    private void PasteFromClipboard_Click(object s, RoutedEventArgs e)
    {
        if (_view != ViewKind.Folder || InTrash) { Status(L.T("여기서는 붙여넣을 수 없습니다.")); return; }
        IDataObject? data;
        try { data = Clipboard.GetDataObject(); }
        catch (Exception) { return; }
        if (data is null) return;
        var at = Desk.MouseWorld();
        if (data.GetData(ClipSession) as string == Session && data.GetData(ClipCards) is string cards)
        {
            var ids = cards.Split(',').Select(long.Parse).Where(id => { try { _core.Document(id); return true; } catch (CoreException) { return false; } }).ToList();
            if (ids.Count > 0)
            {
                var items = ids.Select((id, i) =>
                {
                    var d = _core.Document(id);
                    double x = at is { } p ? p.X + i * 34 : d.X + 34, y = at is { } q ? q.Y + i * 30 : d.Y + 30;
                    return (id, Math.Max(0, x), Math.Max(0, y));
                }).ToList();
                List<long> copies = new();
                if (Try(() => copies = _core.Call<List<long>>("docs.duplicate", new { items = items.Select(i => new object[] { i.id, i.Item2, i.Item3 }), folder = _folderId })))
                {
                    ReloadDocs();
                    Desk.Select(copies);
                    BuildTree();
                    Status(L.F("{0}개 항목을 붙여넣었습니다.", copies.Count));
                }
                return;
            }
        }
        if (data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            ImportFiles(files, at is { } w ? new[] { (double)w.X, w.Y } : null);
        else Status(L.T("붙여넣을 문서가 없습니다."));
    }

    // ------------------------------------------------------------------ copies

    /// <summary>Ctrl+D / "복사": copies next to the originals (one undo step).</summary>
    private void Duplicate_Click(object s, RoutedEventArgs e)
    {
        if (_view != ViewKind.Folder || InTrash) return;
        var items = Desk.SelectedDocs.Select(d => (d.Id, d.X + 34, d.Y + 30)).ToList();
        if (items.Count > 0) CopyCards(items);
    }

    private void CopyCards(IReadOnlyList<(long Id, double X, double Y)> items)
    {
        if (_view != ViewKind.Folder || InTrash) { Status(L.T("여기서는 복사할 수 없습니다.")); return; }
        List<long> copies = new();
        if (!Try(() => copies = _core.Call<List<long>>("docs.duplicate", new { items = items.Select(i => new object[] { i.Id, i.X, i.Y }) }))) return;
        ReloadDocs();
        Desk.Select(copies);
        BuildTree();
        Status(L.F("{0}개 항목을 복사했습니다 (Ctrl+Z로 되돌리기)", copies.Count));
    }

    // ------------------------------------------------------------------ trash

    /// <summary>In the trash: delete the selected items for good (originals are freed when unused).</summary>
    private void DeleteForever_Click(object s, RoutedEventArgs e)
    {
        if (!InTrash) { Status(L.T("휴지통에서만 영구 삭제할 수 있습니다.")); return; }
        var ids = SelectedIds();
        if (ids.Length == 0) { Status(L.T("삭제할 항목을 선택하세요.")); return; }
        if (MessageBox.Show(this, L.F("선택한 {0}개 항목을 영구 삭제할까요? 되돌릴 수 없습니다.", ids.Length), "FastDesk",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        if (Try(() => _core.Call<long>("docs.delete", new { ids })))
        {
            ReloadDocs(keepSelection: false);
            BuildTree();
            Status(L.F("{0}개 항목을 영구 삭제했습니다.", ids.Length));
        }
    }

    // ------------------------------------------------------------------ folder tree context menu

    private void FolderTree_RightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // select the node under the mouse first, like Explorer
        var dep = e.OriginalSource as DependencyObject;
        while (dep is not null and not TreeViewItem) dep = VisualTreeHelper.GetParent(dep);
        if (dep is not TreeViewItem item) return;
        item.IsSelected = true;
        item.Focus();
        e.Handled = true;

        var m = new ContextMenu { PlacementTarget = item };
        void Item(string h, RoutedEventHandler a, bool enabled = true)
        {
            var mi = new MenuItem { Header = L.T(h), IsEnabled = enabled };
            mi.Click += a;
            m.Items.Add(mi);
        }
        switch (item.Tag)
        {
            case ValueTuple<string, long> { Item1: "folder" } f when _sys is not null && f.Item2 == _sys.Trash:
            {
                int n = 0;
                try { n = _core.Documents(_sys.Trash).Count; } catch (CoreException) { }
                Item("휴지통 비우기", EmptyTrash_Click, n > 0);
                Item("모두 복원", (_, _) =>
                {
                    Desk.SelectAll();
                    Restore_Click(this, new RoutedEventArgs());
                    BuildTree();
                }, n > 0);
                break;
            }
            case ValueTuple<string, long> { Item1: "folder" } f:
            {
                var kind = _folders.FirstOrDefault(x => x.Id == f.Item2)?.Kind;
                AddShareFolderItem(m, f.Item2);
                m.Items.Add(new Separator());
                Item("가져오기…", Import_Click);
                Item("새 폴더…", NewFolder_Click, kind is "workspace" or "user");
                if (kind == "user")
                {
                    Item("폴더 이름 바꾸기…", RenameFolder_Click);
                    Item("폴더 삭제", DeleteFolder_Click);
                }
                m.Items.Add(new Separator());
                Item("격자 정렬", ArrangeGrid_Click);
                Item("겹치기", ArrangeStack_Click);
                break;
            }
            case ValueTuple<string, long> { Item1: "link" }:
                Item("폴더 이름 바꾸기…", RenameFolder_Click);
                Item("링크 폴더 제거", DeleteFolder_Click);
                break;
            case ValueTuple<string, string> { Item1: "pc" } pc when pc.Item2.Length > 0:
                Item("탐색기에서 열기", OpenInExplorer_Click);
                Item("이 폴더의 문서 모두 가져오기", (_, _) => ImportPcFolder(pc.Item2));
                Item("링크 폴더로 추가", (_, _) => AddPcFolderAsLink(pc.Item2));
                break;
            case ValueTuple<string, long> { Item1: "linkroot" }:
                Item("링크 폴더 추가…", NewLinkFolder_Click);
                break;
            default:
                return;
        }
        m.Items.Add(new Separator());
        Item("폴더 창 닫기", ToggleSidebar_Click);
        m.IsOpen = true;
    }
}
