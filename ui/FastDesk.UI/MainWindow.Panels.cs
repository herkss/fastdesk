using System.Windows;
using System.Windows.Controls;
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
        SetSetting("ui.preview", on ? "shown" : "hidden");
        _previewDoc = null;
        if (on) UpdatePreview();
    }

    /// <summary>Follow the desk selection (first selected card). Keeps the page when the same document reloads.</summary>
    private void UpdatePreview(bool force = false)
    {
        if (!PreviewOn) return;
        var d = Desk.SelectedDocs.FirstOrDefault();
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
        bool same = _previewDoc == d.Id;
        if (same && !force) return;
        try { _previewPages = _core.Pages(d.Id); }
        catch (CoreException) { _previewPages = new(); }
        if (!same) _previewIndex = 0;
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
        _previewIndex = Math.Clamp(i, 0, _previewPages.Count - 1);
        var p = _previewPages[_previewIndex];
        List<Annotation> anns;
        try { anns = _core.Annotations(p.Id); }
        catch (CoreException) { anns = new(); }
        PreviewCanvas.Show(p, anns, _previewNumbering, _previewIndex, _previewPages.Count, refit);
        PreviewPageLabel.Text = $"{_previewIndex + 1} / {_previewPages.Count}";
    }

    private void PreviewFirst_Click(object s, RoutedEventArgs e) => PreviewGo(0);
    private void PreviewPrev_Click(object s, RoutedEventArgs e) => PreviewGo(_previewIndex - 1);
    private void PreviewNext_Click(object s, RoutedEventArgs e) => PreviewGo(_previewIndex + 1);
    private void PreviewLast_Click(object s, RoutedEventArgs e) => PreviewGo(_previewPages.Count - 1);

    private void PreviewOpen_Click(object s, RoutedEventArgs e)
    {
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
