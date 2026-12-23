using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FastDesk.Core;
using FastDesk.UI.Services;
using Page = FastDesk.Core.Page;

namespace FastDesk.UI;

/// <summary>
/// 협업자 캔버스: folders a collaborator on the same network shares are browsed live (read-only)
/// and documents are copied to my canvas. Nothing on their desk is changed from here.
/// </summary>
public partial class MainWindow
{
    private sealed record RemoteView(long Collab, string Who, long Folder, string FolderName);

    /// <summary>The shared canvas on screen, or null for my own desk.</summary>
    private RemoteView? _remote;
    /// <summary>Folders each online collaborator shares (refreshed in the background).</summary>
    private readonly Dictionary<long, List<RemoteFolder>> _remoteFolders = new();
    private readonly Dictionary<long, List<Page>> _remotePages = new();
    private readonly HashSet<string> _remoteTiles = new();
    private readonly DispatcherTimer _remoteTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private bool _remoteInit, _remoteBusy, _foldersBusy;
    private string _remoteSig = "";

    private void InitRemote()
    {
        if (_remoteInit) return;
        _remoteInit = true;
        RemoteDesk.Attach(_tiles);
        RemoteDesk.ReadOnly = true;
        RemoteDesk.PageSource = RemotePagesOf;
        RemoteDesk.PageShown += (d, i) =>
        {
            FetchShownTile(d);
            if (PreviewOn && _previewDoc == d.Id) PreviewGo(i, refit: false);
        };
        RemoteDesk.OpenRequested += _ => { if (!PreviewOn) SetPreview(true); else UpdatePreview(force: true); };
        RemoteDesk.SelectionChanged += () =>
        {
            Status(RemoteDesk.Selected.Count > 0 ? L.F("{0}개 선택", RemoteDesk.Selected.Count) : "");
            UpdatePreview();
        };
        RemoteDesk.ContextRequested += (doc, _) => ShowRemoteMenu(doc);
        _remoteTimer.Tick += (_, _) =>
        {
            RefreshRemoteFolders();
            if (_remote is not null) RefreshRemote();
        };
        _remoteTimer.Start();
        RefreshRemoteFolders();
    }

    private static string FolderTitle(RemoteFolder f) => f.Kind switch
    {
        "workspace" => L.T("작업 공간"),
        "inbox" => L.T("가상 프린터 수신함"),
        "received" => L.T("받은 문서"),
        "sent" => L.T("보낸 문서"),
        _ => f.Name,
    };

    // ------------------------------------------------------------------ folder tree

    /// <summary>「○○님의 캔버스」 nodes under 공유 (online collaborators that share something).</summary>
    private void AddRemoteNodes(TreeViewItem shareRoot, Func<string, object, string, string?, TreeViewItem> node)
    {
        List<Collaborator> people;
        try { people = _core.Call<List<Collaborator>>("share.collaborators").Where(c => c.Status == "active").ToList(); }
        catch (CoreException) { return; }
        foreach (var c in people)
        {
            if (!_remoteFolders.TryGetValue(c.Id, out var folders) || folders.Count == 0) continue;
            var n = node(L.F("{0}님의 캔버스", c.Display), ("rcollab", c.Id), "", null);
            foreach (var f in folders)
                n.Items.Add(node(FolderTitle(f), ("rfolder", c.Id, f.Id), "", f.Count > 0 ? f.Count.ToString() : null));
            shareRoot.Items.Add(n);
        }
    }

    /// <summary>Ask every online collaborator which folders they share; rebuild the tree when that changed.</summary>
    private async void RefreshRemoteFolders()
    {
        if (_foldersBusy) return;
        _foldersBusy = true;
        try
        {
            List<Collaborator> people;
            try { people = await _core.CallAsync<List<Collaborator>>("share.collaborators"); }
            catch (CoreException) { return; }
            bool changed = false;
            foreach (var c in people)
            {
                List<RemoteFolder> got = new();
                if (c.Status == "active" && c.Online)
                    try { got = await _core.CallAsync<List<RemoteFolder>>("share.remote_folders", new { collab = c.Id }); }
                    catch (CoreException) { }
                var old = _remoteFolders.TryGetValue(c.Id, out var o) ? o : new();
                string Sig(List<RemoteFolder> l) => string.Join("|", l.Select(f => $"{f.Id}:{f.Name}:{f.Count}"));
                if (Sig(old) != Sig(got)) changed = true;
                if (got.Count > 0) _remoteFolders[c.Id] = got; else _remoteFolders.Remove(c.Id);
            }
            foreach (var gone in _remoteFolders.Keys.Where(k => people.All(p => p.Id != k)).ToList())
            {
                _remoteFolders.Remove(gone);
                changed = true;
            }
            if (changed) BuildTree();
            // the folder on screen is no longer shared (or the collaborator left)
            if (_remote is { } rv && (!_remoteFolders.TryGetValue(rv.Collab, out var fs) || fs.All(f => f.Id != rv.Folder)))
            {
                LeaveRemote();
                SelectTreeTag(("folder", _folderId));
                Status(L.F("{0}님이 공유를 끝냈거나 연결이 끊겼습니다.", rv.Who), error: true);
            }
        }
        finally { _foldersBusy = false; }
    }

    /// <summary>Folder context menu: share this canvas with the collaborators (or stop).</summary>
    private void AddShareFolderItem(ContextMenu m, long folder)
    {
        bool on = false;
        try { on = _core.Call<List<long>>("share.shared_folders").Contains(folder); } catch (CoreException) { }
        var mi = new MenuItem { Header = L.T("협업자와 이 캔버스 공유"), IsCheckable = true, IsChecked = on };
        mi.Click += (_, _) =>
        {
            try
            {
                _core.Do("share.share_folder", new { id = folder, on = !on });
                Status(!on ? L.T("공유를 켰습니다. 같은 네트워크의 협업자가 이 캔버스를 보고 문서를 가져갈 수 있습니다 (바꿀 수는 없음).")
                           : L.T("이 캔버스 공유를 껐습니다."));
                BuildTree();
            }
            catch (CoreException ex) { Status(ex.Message, error: true); }
        };
        m.Items.Add(mi);
    }

    private HashSet<long> SharedFolderIds()
    {
        try { return _core.Call<List<long>>("share.shared_folders").ToHashSet(); }
        catch (CoreException) { return new(); }
    }

    // ------------------------------------------------------------------ the shared canvas

    private void EnterRemote(long collab, long folder)
    {
        var f = _remoteFolders.TryGetValue(collab, out var fs) ? fs.FirstOrDefault(x => x.Id == folder) : null;
        if (f is null) return;
        string who = "?";
        try { who = _core.Call<List<Collaborator>>("share.collaborators").FirstOrDefault(c => c.Id == collab)?.Display ?? "?"; } catch (CoreException) { }
        bool same = _remote is { } cur && cur.Collab == collab && cur.Folder == folder;
        _remote = new RemoteView(collab, who, folder, FolderTitle(f));
        if (!same)
        {
            _remoteSig = "";
            _remotePages.Clear();
            RemoteDesk.SetDocuments(new(), keepSelection: false);
        }
        Desk.Select(Array.Empty<long>()); // nothing of my desk stays selected behind the shared canvas
        Desk.Visibility = Visibility.Collapsed;
        DockBar.Visibility = Visibility.Collapsed;
        RemoteDesk.Visibility = Visibility.Visible;
        RemoteBar.Visibility = Visibility.Visible;
        RibbonHost.IsEnabled = false; // ribbon / quick bar act on my desk
        QuickBar.IsEnabled = false;
        LinkPanel.Visibility = Visibility.Collapsed;
        CurrentFolderLabel.Text = L.F("{0}님의 캔버스 › {1} (보기 전용)", who, _remote.FolderName);
        RemoteInfo.Text = L.F("{0}님의 캔버스", who);
        RemoteDesk.Focus();
        RefreshRemote();
    }

    private void LeaveRemote()
    {
        if (_remote is null) return;
        _remote = null;
        RemoteDesk.Visibility = Visibility.Collapsed;
        RemoteBar.Visibility = Visibility.Collapsed;
        Desk.Visibility = Visibility.Visible;
        DockBar.Visibility = Visibility.Visible;
        RibbonHost.IsEnabled = true;
        QuickBar.IsEnabled = true;
        _previewDoc = null;
    }

    private void RemoteRefresh_Click(object s, RoutedEventArgs e)
    {
        _remoteSig = "";
        RefreshRemote();
        RefreshRemoteFolders();
    }

    /// <summary>Reload the cards of the shared canvas (live: every few seconds) and fetch missing thumbnails.</summary>
    private async void RefreshRemote()
    {
        if (_remote is not { } rv || _remoteBusy) return;
        _remoteBusy = true;
        try
        {
            List<DeskDocument> docs;
            try { docs = await _core.CallAsync<List<DeskDocument>>("share.remote_docs", new { collab = rv.Collab, folder = rv.Folder }); }
            catch (CoreException ex)
            {
                if (_remote == rv) Status(L.F("{0}님의 캔버스를 불러오지 못했습니다: {1}", rv.Who, ex.Message), error: true);
                return;
            }
            if (_remote != rv) return;
            var sig = string.Join("|", docs.Select(d => $"{d.Id}:{d.Name}:{d.X}:{d.Y}:{d.Z}:{d.Modified}:{d.PageCount}:{d.Cover?.Blob}"));
            if (sig == _remoteSig) return;
            _remoteSig = sig;
            _remotePages.Clear(); // pages may have changed with the documents
            RemoteDesk.SetDocuments(docs);
            RemoteInfo.Text = L.F("{0}님의 캔버스 · 문서 {1}개", rv.Who, docs.Count);
            UpdatePreview(force: true);
            foreach (var d in docs)
            {
                if (_remote != rv) return;
                if (d.Cover is { } p) await FetchTile(rv, d.Id, p, 0);
            }
        }
        finally { _remoteBusy = false; }
    }

    /// <summary>Bring one page level from the collaborator into the local tile cache (once).</summary>
    private async Task FetchTile(RemoteView rv, long doc, Page p, int level)
    {
        var key = $"{rv.Collab}:{p.Blob}:{p.SrcIndex}:{level}";
        if (!_remoteTiles.Add(key)) return;
        try { await _core.CallAsync<bool>("share.remote_tile", new { collab = rv.Collab, doc, blob = p.Blob, src = p.SrcIndex, level }); }
        catch (CoreException) { _remoteTiles.Remove(key); }
    }

    private async void FetchShownTile(DeskDocument d)
    {
        if (_remote is not { } rv) return;
        int i = RemoteDesk.ShownPage(d.Id);
        if (_remotePages.TryGetValue(d.Id, out var pages) && i < pages.Count) await FetchTile(rv, d.Id, pages[i], 0);
    }

    /// <summary>Card pager source: cached pages, fetched in the background the first time.</summary>
    private List<Page> RemotePagesOf(long doc)
    {
        if (_remotePages.TryGetValue(doc, out var pages)) return pages;
        _remotePages[doc] = new();
        LoadRemotePages(doc);
        return _remotePages[doc];
    }

    private async void LoadRemotePages(long doc)
    {
        if (_remote is not { } rv) return;
        try
        {
            var pages = await _core.CallAsync<List<Page>>("share.remote_pages", new { collab = rv.Collab, doc });
            if (_remote != rv) return;
            _remotePages[doc] = pages;
            RemoteDesk.ForgetPages(doc);
            if (RemoteDesk.Find(doc) is { } d) FetchShownTile(d);
        }
        catch (CoreException) { _remotePages.Remove(doc); }
    }

    // ------------------------------------------------------------------ preview of a shared card

    private List<Annotation> _remoteAnns = new();
    private long _remoteAnnsPage = -1;

    private async void RemotePreview(DeskDocument d, bool force)
    {
        if (_remote is not { } rv) return;
        bool same = _previewDoc == d.Id;
        if (same && !force) return;
        _previewDoc = d.Id;
        _previewNumbering = d.IsBinder ? null : d.PageNumbering;
        PreviewTitle.Text = d.Name;
        if (!same) _previewIndex = RemoteDesk.ShownPage(d.Id);
        List<Page> pages;
        try { pages = await _core.CallAsync<List<Page>>("share.remote_pages", new { collab = rv.Collab, doc = d.Id }); }
        catch (CoreException) { pages = new(); }
        if (_remote != rv || _previewDoc != d.Id) return;
        _remotePages[d.Id] = pages;
        _previewPages = pages;
        PreviewEmpty.Visibility = pages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewCanvas.Visibility = pages.Count == 0 ? Visibility.Hidden : Visibility.Visible;
        PreviewGo(_previewIndex, refit: !same);
    }

    /// <summary>PreviewGo for a shared card: page at once, then its annotations and sharper tiles from the collaborator.</summary>
    private async void RemotePreviewGo(int i, bool refit)
    {
        if (_remote is not { } rv || _previewPages.Count == 0 || _previewDoc is not { } doc) return;
        _previewIndex = Math.Clamp(i, 0, _previewPages.Count - 1);
        var p = _previewPages[_previewIndex];
        PreviewCanvas.Show(p, _remoteAnnsPage == p.Id ? _remoteAnns : new(), _previewNumbering, _previewIndex, _previewPages.Count, refit);
        PreviewPageLabel.Text = $"{_previewIndex + 1} / {_previewPages.Count}";
        try
        {
            var anns = await _core.CallAsync<List<Annotation>>("share.remote_annots", new { collab = rv.Collab, doc, page = p.Id });
            if (_remote != rv || _previewPages.Count <= _previewIndex || _previewPages[_previewIndex].Id != p.Id) return;
            _remoteAnns = anns;
            _remoteAnnsPage = p.Id;
            PreviewCanvas.Show(p, anns, _previewNumbering, _previewIndex, _previewPages.Count, refit: false);
        }
        catch (CoreException) { }
        foreach (var level in new[] { 0, 1, 2 })
        {
            if (_remote != rv) return;
            await FetchTile(rv, doc, p, level);
        }
    }

    // ------------------------------------------------------------------ copy to my canvas

    /// <summary>My canvas the copies go to: the folder I was on (a workspace / user folder), else 작업 공간.</summary>
    private long TakeTarget()
    {
        var kind = _folders.FirstOrDefault(f => f.Id == _folderId)?.Kind;
        return _view == ViewKind.Folder && kind is "workspace" or "user" ? _folderId : _sys.Workspace;
    }

    private void RemoteTake_Click(object s, RoutedEventArgs e) => TakeRemote(open: false);

    private async void TakeRemote(bool open)
    {
        if (_remote is not { } rv) return;
        var ids = RemoteDesk.SelectedDocs.OrderBy(d => d.Y).ThenBy(d => d.X).Select(d => d.Id).ToArray();
        if (ids.Length == 0) { Status(L.T("가져올 문서를 먼저 선택하세요."), error: true); return; }
        long target = TakeTarget();
        var where = _folders.FirstOrDefault(f => f.Id == target) is { } tf && tf.Kind == "user" ? tf.Name : L.T("작업 공간");
        Status(L.F("{0}님의 캔버스에서 {1}개 문서를 가져오는 중…", rv.Who, ids.Length));
        Cursor = System.Windows.Input.Cursors.AppStarting;
        try
        {
            var got = await _core.CallAsync<List<long>>("share.remote_take", new { collab = rv.Collab, ids, folder = target });
            Status(L.F("{0}개 문서를 내 캔버스로 가져왔습니다 → {1} (편집 가능 · Ctrl+Z로 취소)", got.Count, where));
            BuildTree();
            if (open && got.Count > 0) OpenViewer(got[0], 0);
        }
        catch (CoreException ex) { Status(L.T("가져오지 못했습니다: ") + ex.Message, error: true); }
        finally { Cursor = null; }
    }

    private void ShowRemoteMenu(DeskDocument? doc)
    {
        var m = new ContextMenu();
        void Item(string h, Action a, bool enabled = true, string? icon = null)
        {
            var mi = new MenuItem { Header = h, IsEnabled = enabled, Icon = icon is null ? null : MenuIcon(icon) };
            mi.Click += (_, _) => a();
            m.Items.Add(mi);
        }
        bool any = RemoteDesk.Selected.Count > 0;
        Item(L.T("내 캔버스로 가져오기"), () => TakeRemote(open: false), any, "\uE896");
        Item(L.T("가져와서 열기"), () => TakeRemote(open: true), any, "\uE838");
        m.Items.Add(new Separator());
        Item(L.T("미리보기"), () => { if (!PreviewOn) SetPreview(true); else UpdatePreview(force: true); }, any, "\uE721");
        Item(L.T("모두 선택"), RemoteDesk.SelectAll, icon: "\uE8B3");
        Item(L.T("새로 고침"), () => RemoteRefresh_Click(this, new RoutedEventArgs()), icon: "\uE72C");
        m.IsOpen = true;
    }
}
