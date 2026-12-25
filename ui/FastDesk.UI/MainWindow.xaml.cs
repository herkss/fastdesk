using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FastDesk.Core;
using FastDesk.UI.Services;
using Microsoft.Win32;

namespace FastDesk.UI;

public partial class MainWindow : Window
{
    private readonly FastDeskCore _core = App.Core;
    private readonly TileImages _tiles;
    private SystemFolders _sys = null!;
    private List<Folder> _folders = new();

    private enum ViewKind { Folder, Tag, Link, Pc, Ocr }
    private ViewKind _view = ViewKind.Folder;
    private long _folderId;
    private string? _tag;

    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _needsRedraw;

    private sealed record ResultRow(SearchHit Hit, string Title, string Detail);

    public MainWindow()
    {
        InitializeComponent();
        L.Apply(this);
        InitRibbon();
        _tiles = new TileImages(_core, capacity: 1500);
        Desk.Attach(_tiles);
        Desk.OpenRequested += d => OpenViewer(d.Id, Desk.ShownPage(d.Id));
        Desk.PageSource = id => _core.Pages(id);
        // turning a card's page also turns the preview pane when it shows that card
        Desk.PageShown += (d, i) => { if (PreviewOn && _previewDoc == d.Id) PreviewGo(i, refit: false); };
        Desk.MoveCommitted += moves =>
        {
            if (_view != ViewKind.Folder) { ReloadDocs(); return; }
            Try(() => _core.Do("docs.set_positions", new { moves = moves.Select(m => new object[] { m.Id, m.X, m.Y }) }));
        };
        Desk.BindRequested += BindOnto;
        Desk.CopyRequested += CopyCards;
        // Space tapped on the desk turns the preview's page (Shift+Space: back)
        Desk.SpaceTapped += back => { if (PreviewOn) PreviewGo(_previewIndex + (back ? -1 : 1)); };
        Desk.RenameRequested += (d, r) => { if (_view == ViewKind.Folder || _view == ViewKind.Tag) BeginInlineRename(d, r); };
        InitZoomLock();
        try { _core.Do("view.close", new { }); } catch (CoreException) { } // PC files left open for viewing by a crash
        Desk.FilesDropped += (files, at, binder) => ImportFiles(files, new[] { (double)at.X, at.Y }, binder);
        Desk.DragOutRequested += DragCardsOut;
        Desk.SelectionChanged += () =>
        {
            Status(Desk.Selected.Count > 0 ? L.F("{0}개 선택", Desk.Selected.Count) : "");
            UpdateCommandStates();
            UpdatePreview();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.OriginalSource is TextBox || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
            if (e.Key == Key.B) { ToggleSidebar_Click(this, e); e.Handled = true; }
            if (e.Key == Key.P) { Preview_Click(this, e); e.Handled = true; }
        };
        Desk.ContextRequested += (doc, pt) => { _menuAt = Desk.ScreenToWorld(pt); ShowCardMenu(doc); };
        Desk.KeyDown += Desk_KeyDown;

        SourceInitialized += (_, _) => WindowStyling.Apply(this);
        _poll.Tick += (_, _) => PollEvents();
        _statusTimer.Tick += (_, _) => RefreshEngineStatus();
        Loaded += (_, _) =>
        {
            _sys = _core.SystemFolders();
            _folderId = _sys.Workspace;
            BuildTree();
            ReloadDocs();
            Desk.Focus();
            EventHub.DeskEdited += () => _deskEdited = true;
            _poll.Start();
            _statusTimer.Start();
            RefreshEngineStatus();
            Dispatcher.BeginInvoke(SetUpPrinter, DispatcherPriority.ApplicationIdle);
            Dispatcher.BeginInvoke(StartSharing, DispatcherPriority.ApplicationIdle);
            Dispatcher.BeginInvoke(InitRemote, DispatcherPriority.ApplicationIdle);
            if (GetSetting("ui.sidebar") == "hidden") SetSidebar(false, save: false);
            if (GetSetting("ui.preview") == "shown") SetPreview(true);
            UpdateCommandStates();
        };
    }

    // ------------------------------------------------------------------ helpers

    private void Status(string s, bool error = false)
    {
        StatusText.Text = s;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrorText" : "TextPrimary");
    }

    private bool Try(Action a)
    {
        try { a(); return true; }
        catch (CoreException ex) { Status(ex.Message, error: true); MessageBox.Show(this, ex.Message, "FastDesk"); return false; }
    }

    private async Task<bool> TryAsync(Func<Task> a, string busy)
    {
        Status(busy);
        Cursor = Cursors.AppStarting;
        try { await a(); return true; }
        catch (Exception ex) { Status(ex.Message, error: true); MessageBox.Show(this, ex.Message, "FastDesk"); return false; }
        finally { Cursor = null; }
    }

    private long[] SelectedIds() => Desk.SelectedDocs.OrderBy(d => d.Y).ThenBy(d => d.X).Select(d => d.Id).ToArray();

    private void RefreshEngineStatus()
    {
        try
        {
            var s = _core.Status();
            var ocr = s.Ocr ? "Tesseract" : "Windows OCR";
            EngineText.Text = L.F("엔진 {0} · PDFium {1} · OCR {2} · 타일 캐시 {3}/{4} MB · 대기 {5}", FastDeskCore.Version, s.Pdfium ? "✓" : "✗", ocr, s.Tiles.L1Bytes >> 20, s.Tiles.L1Capacity >> 20, s.Tiles.Queued + s.TextPending);
        }
        catch (CoreException) { }
    }

    private bool _deskEdited;
    private bool _previewRedraw;

    private void PollEvents()
    {
        List<CoreEvent> events;
        try { events = _core.PollEvents(); }
        catch (CoreException) { return; }
        bool reload = false, ocrDirty = false;
        foreach (var e in events)
        {
            switch (e.Type)
            {
                case "tile_ready" when e.Blob is not null:
                    _tiles.OnTileReady(e.Blob, e.Page ?? 0);
                    if (e.Level == 0) _needsRedraw = true;
                    // The preview shows sharper levels too: repaint as soon as the shown page's
                    // tiles arrive (not only on the next click).
                    else if (PreviewOn && PreviewCanvas.Page is { } pp && pp.Blob == e.Blob && pp.SrcIndex == (e.Page ?? 0))
                        _previewRedraw = true;
                    break;
                case "document_imported":
                    if (_view == ViewKind.Folder && e.FolderId == _folderId) reload = true;
                    if (e.Source == "print") break; // FastDesk로 인쇄: handled by PrintToDesk_Click
                    if (e.Source == "view") break; // a PC file opened only for viewing
                    if (e.Source == "printer")
                    {
                        var where = _folders.FirstOrDefault(f => f.Id == e.FolderId) is { } tf
                            ? tf.Kind switch { "workspace" => L.T("작업 공간"), "inbox" => L.T("수신함"), _ => tf.Name } : "";
                        Status(L.F("인쇄 도착: {0} → {1} ({2:0} ms)", e.Name, where, e.ElapsedMs));
                        FlashTaskbar();
                        if (e.DocId is long printed) UprightPrintout(printed);
                        // show it on the canvas even when another folder or view is open (e.g. printed
                        // from the anchor count window)
                        if (_remote is null && e.FolderId is long pf && !(_view == ViewKind.Folder && _folderId == pf))
                            _showPrinted = (pf, e.DocId ?? 0);
                        else if (e.DocId is long pd) _selectPrinted = pd;
                    }
                    else Status(L.F("가져옴: {0} ({1:0} ms)", e.Name, e.ElapsedMs));
                    break;
                case "changed":
                    if (e.What == "nearby") break;
                    reload = true;
                    if (e.What is "inbox" or "desk" or "share") BuildTree();
                    break;
                case "share":
                    OnShareEvent(e);
                    break;
                case "text_indexed" when e.Source != "pdf":
                    ocrDirty = true;
                    break;
                case "error":
                    Status(e.Message ?? "error", error: true);
                    break;
            }
            EventHub.Raise(e);
        }
        if (_deskEdited)
        {
            // a viewer extracted / split / edited pages: show it on the desk now, not on the next action
            _deskEdited = false;
            reload = true;
            BuildTree();
        }
        if (ocrDirty) AfterOcr();
        if (_showPrinted is { } sp)
        {
            _showPrinted = null;
            SelectTreeTag(("folder", sp.Folder)); // selecting the folder reloads the desk
            if (_view != ViewKind.Folder || _folderId != sp.Folder)
            {
                _view = ViewKind.Folder;
                _folderId = sp.Folder;
                reload = true;
            }
            else reload = false;
            _selectPrinted = sp.Doc;
        }
        if (reload) ReloadDocs();
        if (_selectPrinted is long sd)
        {
            _selectPrinted = null;
            Desk.Select(new[] { sd });
        }
        if (_needsRedraw)
        {
            _needsRedraw = false;
            Desk.InvalidateVisual();
            if (_remote is not null) RemoteDesk.InvalidateVisual();
            if (PreviewOn) PreviewCanvas.InvalidateVisual();
        }
        else if (_previewRedraw && PreviewOn) PreviewCanvas.InvalidateVisual();
        _previewRedraw = false;
    }

    private void FlashTaskbar()
    {
        if (IsActive) return;
        var info = new FLASHWINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FLASHWINFO>(), hwnd = new WindowInteropHelper(this).Handle, dwFlags = 3 | 12, uCount = 3 };
        FlashWindowEx(ref info);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    // ------------------------------------------------------------------ folder tree

    private void BuildTree()
    {
        _folders = _core.Folders();
        var selectedTag = (FolderTree.SelectedItem as TreeViewItem)?.Tag;
        FolderTree.Items.Clear();
        TreeViewItem Node(string header, object tag, string glyph, string? badge = null)
        {
            var row = new DockPanel();
            if (badge is not null)
            {
                var b = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 0, 6, 1), Margin = new Thickness(6, 0, 4, 0) };
                b.SetResourceReference(Border.BackgroundProperty, "AccentSoft");
                var bt = new TextBlock { Text = badge, FontSize = 11 };
                bt.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                b.Child = bt;
                DockPanel.SetDock(b, Dock.Right);
                row.Children.Add(b);
            }
            var icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, Width = 22, VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            row.Children.Add(icon);
            row.Children.Add(new TextBlock { Text = header, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            return new TreeViewItem { Header = row, Tag = tag, IsExpanded = true };
        }
        var shared = SharedFolderIds();
        string? SharedBadge(long id) => shared.Contains(id) ? L.T("공유") : null;
        void AddChildren(TreeViewItem parent, long parentId)
        {
            foreach (var f in _folders.Where(f => f.ParentId == parentId && f.Kind == "user"))
            {
                var n = Node(f.Name, ("folder", f.Id), "\uE8B7", SharedBadge(f.Id));
                AddChildren(n, f.Id);
                parent.Items.Add(n);
            }
        }
        foreach (var f in _folders.Where(f => f.ParentId is null))
        {
            switch (f.Kind)
            {
                case "workspace":
                {
                    var n = Node(L.T("작업 공간"), ("folder", f.Id), "\uE80F", SharedBadge(f.Id));
                    AddChildren(n, f.Id);
                    FolderTree.Items.Add(n);
                    break;
                }
                case "inbox":
                {
                    int count = 0;
                    try { count = _core.Documents(f.Id).Count; } catch (CoreException) { }
                    FolderTree.Items.Add(Node(L.T("가상 프린터 수신함"), ("folder", f.Id), "\uE749", count > 0 ? count.ToString() : null));
                    FolderTree.Items.Add(ShareNode((h, t, g, b) => Node(h, t, g, b)));
                    int ocr = OcrCount();
                    FolderTree.Items.Add(Node(L.T("OCR 저장소"), ("ocr", 0L), "\uE8D2", ocr > 0 ? ocr.ToString() : null));
                    break;
                }
                case "link":
                {
                    var n = Node(L.T("링크 폴더"), ("linkroot", 0L), "\uE71B");
                    foreach (var l in _folders.Where(x => x.ParentId == f.Id && x.Kind == "link"))
                        n.Items.Add(Node(l.Name, ("link", l.Id), "\uE8B7"));
                    FolderTree.Items.Add(n);
                    break;
                }
                case "tags":
                {
                    FolderTree.Items.Add(PcNode((h, t, g, b) => Node(h, t, g, b)));
                    var n = Node(L.T("태그"), ("none", 0L), "\uE8EC");
                    foreach (var t in _core.Tags())
                        n.Items.Add(Node(t.Name, ("tag", t.Name), "\uE8EC", t.Count.ToString()));
                    FolderTree.Items.Add(n);
                    break;
                }
                case "trash":
                    FolderTree.Items.Add(Node(L.T("휴지통"), ("folder", f.Id), "\uE74D"));
                    break;
            }
        }
        if (selectedTag is not null) SelectTreeTag(selectedTag);
    }

    private bool SelectTreeTag(object tag)
    {
        bool Walk(ItemCollection items)
        {
            foreach (TreeViewItem it in items)
            {
                if (Equals(it.Tag, tag)) { it.IsSelected = true; it.BringIntoView(); return true; }
                if (Walk(it.Items)) return true;
            }
            return false;
        }
        return Walk(FolderTree.Items);
    }

    private void FolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (FolderTree.SelectedItem is not TreeViewItem { Tag: var tag }) return;
        if (tag is ValueTuple<string, long, long> { Item1: "rfolder" } rf)
        {
            EnterRemote(rf.Item2, rf.Item3);
            return;
        }
        if (tag is ValueTuple<string, long> { Item1: "folder" or "link" or "ocr" } or ValueTuple<string, string>) LeaveRemote();
        switch (tag)
        {
            case ValueTuple<string, long> { Item1: "ocr" }:
                _view = ViewKind.Ocr;
                break;
            case ValueTuple<string, string> { Item1: "pc" } pc:
                _view = ViewKind.Pc;
                _pcPath = pc.Item2.Length == 0 ? null : pc.Item2;
                break;
            case ValueTuple<string, long> { Item1: "folder" } f:
                _view = ViewKind.Folder;
                _folderId = f.Item2;
                break;
            case ValueTuple<string, long> { Item1: "link" } l:
                _view = ViewKind.Link;
                _folderId = l.Item2;
                break;
            case ValueTuple<string, string> t:
                _view = ViewKind.Tag;
                _tag = t.Item2;
                break;
            default:
                return;
        }
        ReloadDocs(keepSelection: false);
    }

    private long? _printTarget;
    private (long Folder, long Doc)? _showPrinted;
    private long? _selectPrinted;

    /// <summary>Jobs printed to the FastDesk printer land on the desk currently shown.</summary>
    private void RememberPrintTarget()
    {
        // the inbox is never a print target: printouts go onto a desk (the workspace by default)
        if (_view != ViewKind.Folder || _folderId == _sys.Trash || _folderId == _sys.Inbox || _printTarget == _folderId) return;
        _printTarget = _folderId;
        try { _core.Do("settings.set", new { key = "printer.target_folder", value = _folderId.ToString() }); }
        catch (CoreException) { }
    }

    private async void SetUpPrinter()
    {
        var inbox = _core.Status().InboxDir;
        try
        {
            if (PrinterSetup.IsInstalled)
            {
                PrinterSetup.EnsureAgent(inbox);
                return;
            }
            if (!PrinterSetup.AgentAvailable || _core.Call<string?>("settings.get", new { key = "printer.prompted" }) == "1") return;
            _core.Do("settings.set", new { key = "printer.prompted", value = "1" });
            if (MessageBox.Show(this,
                    L.T("FastDesk 가상 프린터를 설치할까요?\n\n설치하면 브라우저·엑셀 등 모든 프로그램의 인쇄 창에 \"FastDesk\"가 나타나고, 인쇄한 문서가 지금 보고 있는 데스크에 PDF 문서로 들어옵니다.\n(관리자 확인 창이 한 번 표시됩니다)"),
                    L.T("FastDesk 프린터"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            await InstallPrinter();
        }
        catch (Exception ex) { Status(L.T("프린터 설정: ") + ex.Message, error: true); }
    }

    private async Task InstallPrinter()
    {
        Status(L.T("FastDesk 프린터 설치 중… (관리자 확인 창에서 '예'를 눌러 주세요)"));
        bool ok = false;
        try { ok = await PrinterSetup.InstallAsync(_core.Status().InboxDir); }
        catch (Exception ex) { Status(ex.Message, error: true); }
        if (ok) Status(L.T("FastDesk 프린터 설치 완료 — 다른 프로그램의 인쇄 창에서 \"FastDesk\"를 선택하세요."));
        else Status(L.T("FastDesk 프린터를 설치하지 못했습니다."), error: true);
    }

    private async void InstallPrinter_Click(object s, RoutedEventArgs e) => await InstallPrinter();

    private void ReloadDocs(bool keepSelection = true)
    {
        RememberPrintTarget();
        LinkPanel.Visibility = _view is ViewKind.Link or ViewKind.Pc ? Visibility.Visible : Visibility.Collapsed;
        if (_view != ViewKind.Ocr) HideOcrLibrary();
        try
        {
            switch (_view)
            {
                case ViewKind.Folder:
                    Desk.SetDocuments(_core.Documents(_folderId), keepSelection);
                    CurrentFolderLabel.Text = _folders.FirstOrDefault(f => f.Id == _folderId) is { } f
                        ? f.Kind switch { "workspace" => L.T("작업 공간"), "inbox" => L.T("가상 프린터 수신함"), "trash" => L.T("휴지통"), "received" => L.T("받은 문서"), "sent" => L.T("보낸 문서"), _ => f.Name }
                        : "";
                    break;
                case ViewKind.Tag:
                {
                    // Tag view is a virtual collection: lay cards out in a temporary grid.
                    var docs = _core.DocumentsByTag(_tag!);
                    for (int i = 0; i < docs.Count; i++)
                    {
                        docs[i].X = 30 + i % 6 * 180;
                        docs[i].Y = 30 + i / 6 * 230;
                    }
                    Desk.SetDocuments(docs, keepSelection);
                    CurrentFolderLabel.Text = "# " + _tag;
                    break;
                }
                case ViewKind.Pc:
                    ShowPcFolder();
                    break;
                case ViewKind.Ocr:
                    ShowOcrLibrary();
                    break;
                case ViewKind.Link:
                {
                    var lf = _folders.First(x => x.Id == _folderId);
                    LinkPath.Text = lf.LinkPath ?? "";
                    LinkList.ItemsSource = _core.Call<List<LinkEntry>>("link.list", new { id = _folderId }).Where(x => !x.IsDir).ToList();
                    CurrentFolderLabel.Text = lf.Name;
                    break;
                }
            }
        }
        catch (CoreException ex) { Status(ex.Message, error: true); }
        if (_remote is { } rv)
        {
            // my desk reloaded behind a shared canvas: keep showing theirs
            LinkPanel.Visibility = Visibility.Collapsed;
            CurrentFolderLabel.Text = L.F("{0}님의 캔버스 › {1} (보기 전용)", rv.Who, rv.FolderName);
        }
        UpdatePreview(force: true);
        UpdateCommandStates();
    }

    private long TargetFolder() => _view == ViewKind.Folder && _folderId != _sys.Trash ? _folderId : _sys.Workspace;

    // ------------------------------------------------------------------ desk keyboard / context menu

    private void Desk_KeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (e.Key)
        {
            case Key.S when ctrl && shift: SplitPages_Click(this, e); e.Handled = true; break;
            // page / binder operations (not in the trash)
            case Key.R when ctrl && !shift && !InTrash: RotateR_Click(this, e); e.Handled = true; break;
            case Key.L when ctrl && !shift && !InTrash: RotateL_Click(this, e); e.Handled = true; break;
            case Key.N when ctrl && shift && !InTrash: SplitEvery_Click(this, e); e.Handled = true; break;
            case Key.M when ctrl && !shift && !InTrash: Merge_Click(this, e); e.Handled = true; break;
            case Key.G when ctrl && !shift && !InTrash: Bind_Click(this, e); e.Handled = true; break;
            case Key.G when ctrl && shift && !InTrash: Unbind_Click(this, e); e.Handled = true; break;
            case Key.Delete when InTrash: DeleteForever_Click(this, e); e.Handled = true; break;
            case Key.Delete: Trash_Click(this, e); e.Handled = true; break;
            case Key.D when ctrl: Duplicate_Click(this, e); e.Handled = true; break;
            case Key.F2: Rename_Click(this, e); e.Handled = true; break;
            case Key.C when ctrl: CopyToClipboard_Click(this, e); e.Handled = true; break;
            case Key.V when ctrl: PasteFromClipboard_Click(this, e); e.Handled = true; break;
            case Key.A when ctrl: Desk.SelectAll(); e.Handled = true; break;
            case Key.System when e.SystemKey == Key.Enter: Properties_Click(this, e); e.Handled = true; break;
            case Key.Enter: Open_Click(this, e); e.Handled = true; break;
            case Key.OemPlus when ctrl: Desk.ZoomBy(1.2f); e.Handled = true; break;
            case Key.OemMinus when ctrl: Desk.ZoomBy(1 / 1.2f); e.Handled = true; break;
        }
    }

    private void ShowCardMenu(DeskDocument? doc)
    {
        var m = new ContextMenu();
        void Item(string h, RoutedEventHandler a, bool enabled = true, string? key = null, string? icon = null, bool mirror = false)
        {
            var mi = new MenuItem { Header = h, IsEnabled = enabled, InputGestureText = key ?? "", Icon = icon is null ? null : MenuIcon(icon, mirror) };
            mi.Click += a;
            m.Items.Add(mi);
        }
        if (doc is null && InTrash)
        {
            Item(L.T("휴지통 비우기"), EmptyTrash_Click, icon: "\uE74D");
        }
        else if (doc is null)
        {
            Item(L.T("빈 페이지 만들기…"), NewBlank_Click, _view == ViewKind.Folder, icon: "\uE8A5");
            m.Items.Add(new Separator());
            Item(L.T("가져오기…"), Import_Click, icon: "\uE8B5");
            Item(L.T("붙여넣기"), PasteFromClipboard_Click, icon: "\uE77F");
            Item(L.T("격자 정렬"), ArrangeGrid_Click, icon: "\uE8A9");
            Item(L.T("겹치기"), ArrangeStack_Click, icon: "\uE81E");
            Item(L.T("전체 보기"), ZoomFit_Click, icon: "\uE740");
        }
        else
        {
            bool inTrash = InTrash;
            if (inTrash)
            {
                Item(L.T("열기"), Open_Click, icon: "\uE838");
                Item(L.T("미리보기"), (_, _) => SetPreview(true), icon: "\uE721");
                m.Items.Add(new Separator());
                Item(L.T("복원"), Restore_Click, icon: "\uE777");
                Item(L.T("영구 삭제"), DeleteForever_Click, icon: "\uE74D");
                m.Items.Add(new Separator());
                Item(L.T("휴지통 비우기"), EmptyTrash_Click, icon: "\uE74D");
                m.Items.Add(new Separator());
                Item(L.T("등록정보…"), Properties_Click, icon: "\uE946");
                m.IsOpen = true;
                return;
            }
            Item(L.T("열기"), Open_Click, icon: "\uE838");
            Item(L.T("미리보기"), (_, _) => SetPreview(true), icon: "\uE721");
            Item(L.T("이름 바꾸기"), Rename_Click, icon: "\uE8AC");
            Item(L.T("복사"), CopyToClipboard_Click, icon: "\uE8C8");
            Item(L.T("복제"), Duplicate_Click, _view == ViewKind.Folder, icon: "\uE710");
            m.Items.Add(new Separator());
            AddShareMenu(m, doc);
            var print = new MenuItem { Header = L.T("인쇄"), IsEnabled = !inTrash, Icon = MenuIcon("\uE749") };
            var toDesk = new MenuItem { Header = L.T("FastDesk로 인쇄 (데스크에 PDF로)"), Icon = MenuIcon("\uE8A5") };
            toDesk.Click += PrintToDesk_Click;
            var toPrinter = new MenuItem { Header = L.T("기본 프린터로 인쇄…"), Icon = MenuIcon("\uE749") };
            toPrinter.Click += PrintToPrinter_Click;
            print.Items.Add(toDesk);
            print.Items.Add(toPrinter);
            m.Items.Add(print);
            var (pa, pb) = PaperSwap.Pair(_core);
            Item($"{pa} ↔ {pb}", PaperSwap_Click, !inTrash, icon: "\uE8B3");
            m.Items.Add(new Separator());
            Item(L.T("묶기"), Bind_Click, Desk.Selected.Count > 1, "Ctrl+G", icon: "\uE723");
            Item(L.T("풀기"), Unbind_Click, doc.IsBinder, "Ctrl+Shift+G", icon: "\uE77A");
            Item(L.T("하나로 합치기"), Merge_Click, Desk.Selected.Count > 1 || doc.IsBinder, "Ctrl+M", icon: "\uE8F1");
            Item(L.T("한 장씩 분할"), SplitPages_Click, Desk.SelectedDocs.Any(d => d.PageCount > 1), "Ctrl+Shift+S", icon: "\uE8C6");
            Item(L.T("N쪽씩 분할…"), SplitEvery_Click, Desk.SelectedDocs.Any(d => !d.IsBinder && d.PageCount > 1), "Ctrl+Shift+N", icon: "\uE8A9");
            Item(L.T("오른쪽으로 회전"), RotateR_Click, key: "Ctrl+R", icon: "\uE7AD");
            Item(L.T("내용 바로 세우기"), Upright_Click, icon: "\uE7AD");
            Item(L.T("왼쪽으로 회전"), RotateL_Click, key: "Ctrl+L", icon: "\uE7AD", mirror: true);
            Item(L.T("태그…"), Tag_Click, icon: "\uE8EC");
            Item(L.T("다른 폴더로 이동…"), MoveToFolder_Click, icon: "\uE8DE");
            m.Items.Add(new Separator());
            Item(L.T("PDF 내보내기…"), ExportPdf_Click, icon: "\uEDE1");
            Item(L.T("이미지 내보내기…"), ExportImages_Click, icon: "\uE91B");
            Item(L.T(".fdesk 저장…"), SavePackage_Click, icon: "\uE74E");
            Item(L.T("OCR 실행"), Ocr_Click, icon: "\uE8D2");
            var calc = new MenuItem { Header = L.T("도면 산출 (aiwa)"), Icon = MenuIcon("\uE8EF") };
            var anchor = new MenuItem { Header = L.T("앙카 산출…"), Icon = MenuIcon("\uE8EF") };
            anchor.Click += AnchorCount_Click;
            var sleeve = new MenuItem { Header = L.T("스리브 산출…"), Icon = MenuIcon("\uE8EF") };
            sleeve.Click += SleeveCount_Click;
            calc.Items.Add(anchor);
            calc.Items.Add(sleeve);
            m.Items.Add(calc);
            m.Items.Add(new Separator());
            Item(L.T("휴지통으로"), Trash_Click, icon: "\uE74D");
            m.Items.Add(new Separator());
            var props = new MenuItem { Header = L.T("등록정보…"), InputGestureText = "Alt+Enter", Icon = MenuIcon("\uE946") };
            props.Click += Properties_Click;
            m.Items.Add(props);
        }
        m.IsOpen = true;
    }

    /// <summary>Icon for a context-menu row (Segoe Fluent / MDL2 glyph; <paramref name="mirror"/> flips it, e.g. rotate left).</summary>
    internal static TextBlock MenuIcon(string glyph, bool mirror = false) => new()
    {
        Text = glyph,
        FontFamily = (FontFamily)Application.Current.FindResource("IconFont"),
        FontSize = 14,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Left,
        RenderTransformOrigin = new Point(0.5, 0.5),
        RenderTransform = mirror ? new ScaleTransform(-1, 1) : Transform.Identity,
    };

    // ------------------------------------------------------------------ commands

    public void OpenFromCommandLine(string[] args)
    {
        var packages = args.Where(a => a.EndsWith(".fdesk", StringComparison.OrdinalIgnoreCase) || a.EndsWith(".fdb", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var p in packages) _ = RestorePackage(p);
        var files = args.Except(packages).Where(File.Exists).ToArray();
        if (files.Length > 0) ImportFiles(files, null);
    }

    private void OpenViewer(long id, int page)
    {
        var w = new ViewerWindow(id, page, _tiles) { Owner = this };
        w.Show();
    }

    private void Open_Click(object s, RoutedEventArgs e)
    {
        foreach (var id in SelectedIds().Take(5)) OpenViewer(id, 0);
        MarkRead(SelectedIds());
    }

    private bool IsBinderId(long id)
    {
        try { return _core.Document(id).IsBinder; }
        catch (CoreException) { return false; }
    }

    private async void ImportFiles(string[] files, double[]? pos, long? intoBinder = null)
    {
        var xdw = files.Where(IsDocuWorks).ToArray();
        if (xdw.Length > 0) { ConvertDocuWorks(xdw); files = files.Except(xdw).ToArray(); }
        var shares = files.Where(f => f.EndsWith(".fdshare", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (shares.Length > 0) ImportShareFiles(shares);
        var packages = files.Where(f => f.EndsWith(".fdesk", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var p in packages) await RestorePackage(p);
        var docs = files.Except(packages).Except(shares).ToArray();
        if (docs.Length == 0) return;
        ImportResult? r = null;
        await TryAsync(async () => r = await _core.CallAsync<ImportResult>("import.files", new { paths = docs, folder = TargetFolder(), pos }), L.F("{0}개 파일 가져오는 중…", docs.Length));
        if (r is null) return;
        // Dropped onto a binder: plain documents join it, but a binder that came back from a
        // FastDesk PDF stays a binder of its own (it is never taken apart).
        var plain = intoBinder is null ? new List<long>() : r.Ids.Where(id => !IsBinderId(id)).ToList();
        if (intoBinder is { } b && plain.Count > 0 && Try(() => _core.Do("docs.add_to_binder", new { binder = b, ids = plain })))
        {
            ReloadDocs();
            Desk.Select(r.Ids.Except(plain).Append(b));
            Status(L.F("{0}개 문서를 묶음에 추가했습니다.", plain.Count));
            return;
        }
        ReloadDocs();
        Desk.Select(r.Ids);
        Status(r.Errors.Count == 0 ? L.F("{0}개 문서를 가져왔습니다.", r.Ids.Count) : L.F("가져오기 오류: {0}", string.Join("; ", r.Errors)), r.Errors.Count > 0);
    }

    /// <summary>
    /// Cards dragged out of the desk onto Explorer/the desktop/a mail become files: each
    /// document or binder is written as one standard PDF (exactly as displayed). Hold Shift
    /// to drag out .fdesk packages instead (editable in FastDesk).
    /// </summary>
    private async void DragCardsOut(IReadOnlyList<long> ids)
    {
        if (ids.Count == 0) return;
        bool package = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var dir = Path.Combine(Path.GetTempPath(), "FastDeskDrag", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var docs = ids.Select(id => _core.Document(id)).ToList();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        Cursor = Cursors.Wait;
        Status(L.T("끌어서 내보낼 파일 만드는 중…"));
        try
        {
            foreach (var d in docs)
            {
                var stem = ViewerWindow.DeskFileName(d.Name);
                var name = stem;
                for (int n = 2; !used.Add(name); n++) name = $"{stem} ({n})";
                var path = Path.Combine(dir, name + (package ? ".fdesk" : ".pdf"));
                if (package) await _core.DoAsync("package.save", new { ids = new[] { d.Id }, path });
                // A normal PDF everywhere, but it carries the FastDesk recipe: dragged back in, it is editable again.
                else await _core.DoAsync("export.pdf_package", new { ids = new[] { d.Id }, path });
                files.Add(path);
            }
        }
        catch (Exception ex)
        {
            Status(ex.Message, error: true);
            return;
        }
        finally { Cursor = null; }
        if (Mouse.LeftButton != MouseButtonState.Pressed)
        {
            // Button released while the files were being made: offer them instead of dropping nowhere.
            Status(L.F("파일을 만들었습니다: {0}", dir));
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
            return;
        }
        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, files.ToArray());
        data.SetData("FastDesk.Cards", ids.ToArray());
        var result = DragDrop.DoDragDrop(Desk, data, DragDropEffects.Copy);
        Status(result == DragDropEffects.Copy ? L.F("{0}개 파일을 복사했습니다 ({1}).", files.Count, package ? ".fdesk" : "PDF") : "");
    }

    private void Import_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Filter = L.T("문서|*.pdf;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.bmp;*.gif;*.webp;*.fdesk;*.fdshare|모든 파일|*.*") + "|DocuWorks|*.xdw;*.xbd" };
        if (dlg.ShowDialog(this) == true) ImportFiles(dlg.FileNames, null);
    }

    private async void Scan_Click(object s, RoutedEventArgs e)
    {
        var scanner = new WiaScanner();
        if (!scanner.IsAvailable) { MessageBox.Show(this, L.T("WIA 스캐너를 사용할 수 없습니다.")); return; }
        IReadOnlyList<string> files;
        try { files = scanner.Acquire(new WindowInteropHelper(this).Handle); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, L.T("스캔")); return; }
        if (files.Count == 0) return;
        bool ocr = MessageBox.Show(this, L.T("스캔한 문서에 OCR을 실행할까요?"), L.T("스캔"), MessageBoxButton.YesNo) == MessageBoxResult.Yes;
        long id = 0;
        await TryAsync(async () => id = await _core.CallAsync<long>("import.scan", new { paths = files, name = $"Scan {DateTime.Now:yyyy-MM-dd HH-mm}", auto_ocr = ocr && _core.Status().Ocr }), L.T("스캔 문서 가져오는 중…"));
        if (id != 0 && ocr && !_core.Status().Ocr)
            await TryAsync(() => WindowsOcr.RecognizeAsync(_core, _core.Pages(id)), L.T("Windows OCR 처리 중…"));
        SelectTreeTag(("folder", _sys.Inbox));
        Status(L.T("스캔 문서를 수신함에 추가했습니다."));
    }

    /// <summary>
    /// Cards dropped onto another card are bound in drag order: the dragged documents first,
    /// then the card they were dropped on (A onto B → 1. A, 2. B; then C onto that binder → 3. C).
    /// The binder takes the place of the card underneath.
    /// </summary>
    private void BindOnto(IReadOnlyList<long> dragged, long target)
    {
        if (_view != ViewKind.Folder || InTrash) return;
        var order = Desk.SelectedDocs.Where(d => dragged.Contains(d.Id)).OrderBy(d => d.Y).ThenBy(d => d.X).Select(d => d.Id).ToArray();
        var t = Desk.Find(target);
        if (t is { IsBinder: true })
        {
            if (Try(() => _core.Do("docs.add_to_binder", new { binder = target, ids = order })))
            {
                ReloadDocs();
                Desk.Select(new[] { target });
                Status(L.F("{0}개 문서를 묶음에 추가했습니다.", order.Length));
            }
            return;
        }
        long b = 0;
        if (Try(() => b = _core.Call<long>("docs.bind", new { ids = order.Append(target).ToArray(), at = target })))
        {
            ReloadDocs();
            Desk.Select(new[] { b });
            Status(L.F("{0}개 문서를 묶었습니다.", order.Length + 1));
        }
        else ReloadDocs();
    }

    private SkiaSharp.SKPoint? _menuAt;

    /// <summary>New document of blank pages in the chosen paper size, where the desk was right-clicked.</summary>
    private void NewBlank_Click(object s, RoutedEventArgs e)
    {
        if (_view != ViewKind.Folder || InTrash) { Status(L.T("여기서는 만들 수 없습니다.")); return; }
        var at = _menuAt;
        _menuAt = null;
        if (BlankPageDialog.Show(this, _core) is not { } r) return;
        double[]? pos = at is { } p ? new[] { (double)p.X, p.Y } : null;
        long id = 0;
        if (!Try(() => id = _core.Call<long>("docs.create_blank", new { name = r.Name, width = r.WidthPt, height = r.HeightPt, count = r.Count, folder = _folderId, pos }))) return;
        ReloadDocs();
        Desk.Select(new[] { id });
        Status(L.F("빈 문서를 만들었습니다: {0} ({1}페이지)", r.Name, r.Count));
    }

    private void Bind_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length < 2) { Status(L.T("묶을 문서를 2개 이상 선택하세요.")); return; }
        var name = Dialogs.Prompt(this, L.T("묶기"), L.T("바인더 이름:"), Desk.SelectedDocs.First().Name);
        if (name is null) return;
        long b = 0;
        if (Try(() => b = _core.Call<long>("docs.bind", new { ids, name }))) { ReloadDocs(); Desk.Select(new[] { b }); }
    }

    private void Unbind_Click(object s, RoutedEventArgs e)
    {
        var binders = Desk.SelectedDocs.Where(d => d.IsBinder).Select(d => d.Id).ToList();
        if (binders.Count == 0) return;
        var released = new List<long>();
        foreach (var b in binders) Try(() => released.AddRange(_core.Call<List<long>>("docs.unbind", new { id = b })));
        ReloadDocs();
        Desk.Select(released);
        TurnUpright(released);
    }

    private void Merge_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        if (ids.Length == 1 && !Desk.SelectedDocs.Any(d => d.IsBinder)) { Status(L.T("합칠 문서를 2개 이상 선택하거나 묶음을 선택하세요.")); return; }
        long m = 0;
        if (Try(() => m = _core.Call<long>("docs.merge", new { ids }))) { ReloadDocs(); Desk.Select(new[] { m }); }
    }

    private void SplitEvery_Click(object s, RoutedEventArgs e)
    {
        var docs = Desk.SelectedDocs.Where(d => !d.IsBinder && d.PageCount > 1).ToList();
        if (docs.Count == 0) { Status(L.T("2페이지 이상인 문서를 선택하세요.")); return; }
        if (Dialogs.PromptInt(this, L.T("분할"), L.T("몇 페이지마다 나눌까요?"), 1) is not { } n) return;
        var parts = new List<long>();
        foreach (var d in docs)
            if (Try(() => parts.AddRange(_core.Call<List<long>>("docs.split_every", new { id = d.Id, n })))) parts.Add(d.Id);
        ReloadDocs();
        Desk.Select(parts);
        TurnUpright(parts);
    }

    /// <summary>Split every selected multi-page card into single pages, no questions asked (a binder is unbound first).</summary>
    private void SplitPages_Click(object s, RoutedEventArgs e)
    {
        if (InTrash || _remote is not null) return;
        var docs = Desk.SelectedDocs.Where(d => d.PageCount > 1).ToList();
        if (docs.Count == 0) { Status(L.T("2페이지 이상인 문서를 선택하세요.")); return; }
        var parts = new List<long>();
        foreach (var d in docs)
        {
            var singles = new List<long>();
            if (d.IsBinder) Try(() => singles.AddRange(_core.Call<List<long>>("docs.unbind", new { id = d.Id })));
            else singles.Add(d.Id);
            var group = new List<long>(); // in page order
            foreach (var id in singles)
            {
                group.Add(id);
                if (_core.Pages(id).Count > 1)
                    Try(() => group.AddRange(_core.Call<List<long>>("docs.split_every", new { id, n = 1 })));
            }
            if (d.IsBinder && group.Count > 1)
            {
                // A binder's documents were split one after another: restack the whole set so the
                // first page is in front and the last at the back (positions stay as they are).
                var moves = new List<object[]>();
                foreach (var id in Enumerable.Reverse(group))
                    try { var doc = _core.Document(id); moves.Add(new object[] { id, doc.X, doc.Y }); } catch (CoreException) { }
                Try(() => _core.Do("docs.set_positions", new { moves }));
            }
            parts.AddRange(group);
        }
        ReloadDocs();
        Desk.Select(parts);
        Status(L.F("한 장씩 분할했습니다: {0}장", parts.Count));
        TurnUpright(parts);
    }

    // ------------------------------------------------------------------ 앙카 / 스리브 산출 (aiwa engine)

    private void AnchorCount_Click(object s, RoutedEventArgs e) => OpenCount("anchor");
    private void SleeveCount_Click(object s, RoutedEventArgs e) => OpenCount("sleeve");

    private void OpenCount(string mode)
    {
        if (Desk.SelectedDocs.FirstOrDefault() is not { } doc) { Status(L.T("산출할 도면 PDF를 선택하세요.")); return; }
        OpenCount(doc, mode, null);
    }

    /// <summary>Count a document (from the viewer: starting on that page, 1-based).</summary>
    public void OpenCount(DeskDocument doc, string mode, int? page) =>
        AnchorWindow.Open(this, _core, new AnchorWindow.Host(PlaceCountReport), doc, mode, page);

    /// <summary>A finished count (PDF report) goes onto the current desk as a document.</summary>
    private async Task PlaceCountReport(string pdf, string name)
    {
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        var dir = Path.Combine(Path.GetTempPath(), "FastDeskAnchor", "out-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, (safe.Length > 0 ? safe : "report") + ".pdf");
        File.Copy(pdf, path, overwrite: true);
        var r = await _core.CallAsync<ImportResult>("import.files", new { paths = new[] { path }, folder = TargetFolder() });
        if (_view == ViewKind.Folder) ReloadDocs();
        Desk.Select(r.Ids);
        Status(L.F("산출 결과를 데스크에 놓았습니다: {0}", Path.GetFileNameWithoutExtension(path)));
    }

    private void RotateSelected(int delta)
    {
        var pageIds = new List<long>();
        foreach (var id in SelectedIds()) pageIds.AddRange(_core.Pages(id).Select(p => p.Id));
        if (pageIds.Count > 0 && Try(() => _core.Do("pages.rotate", new { ids = pageIds, delta }))) ReloadDocs();
    }

    private void RotateL_Click(object s, RoutedEventArgs e) => RotateSelected(-90);
    private void RotateR_Click(object s, RoutedEventArgs e) => RotateSelected(90);

    private void Arrange(string mode)
    {
        if (_view != ViewKind.Folder) return;
        var sort = (SortBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "name";
        int columns = Math.Max(1, (int)((Desk.ActualWidth / Desk.Zoom - 30) / 180));
        var ids = Desk.Selected.Count > 1 ? SelectedIds() : null;
        if (Try(() => _core.Do("docs.arrange", new { folder = _folderId, ids, mode, sort, columns }))) ReloadDocs();
    }

    private void ArrangeGrid_Click(object s, RoutedEventArgs e) => Arrange("grid");
    private void ArrangeStack_Click(object s, RoutedEventArgs e) => Arrange("stack");

    private void Tag_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        var t = Dialogs.Prompt(this, L.T("태그"), L.T("추가할 태그 (앞에 '-'를 붙이면 제거):"), "");
        if (string.IsNullOrWhiteSpace(t)) return;
        t = t.Trim();
        if (t.StartsWith('-')) Try(() => _core.Do("tags.remove", new { ids, tag = t[1..].Trim() }));
        else Try(() => _core.Do("tags.add", new { ids, tag = t }));
        BuildTree();
        ReloadDocs();
    }

    private void MoveToFolder_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        if (Dialogs.ChooseFolder(this, _folders) is not { } f) return;
        if (Try(() => _core.Do("docs.move_to_folder", new { ids, folder = f }))) { ReloadDocs(); BuildTree(); }
    }

    /// <summary>Right-click → 등록정보 (Alt+Enter): properties of the selected card.</summary>
    private void Properties_Click(object s, RoutedEventArgs e)
    {
        var d = Desk.SelectedDocs.FirstOrDefault();
        if (d is null) { Status(L.T("문서를 선택하세요.")); return; }
        DocProperties? p = null;
        if (!Try(() => p = _core.Call<DocProperties>("docs.properties", new { id = d.Id })) || p is null) return;
        Action? rename = _view == ViewKind.Folder ? () => Rename_Click(this, new RoutedEventArgs()) : null;
        new PropertiesWindow(p, rename) { Owner = this }.ShowDialog();
    }

    private void Rename_Click(object s, RoutedEventArgs e)
    {
        var d = Desk.SelectedDocs.FirstOrDefault();
        if (d is null) return;
        if (_view == ViewKind.Folder && Desk.LabelRect(d.Id) is { } rect) { BeginInlineRename(d, rect); return; }
        var name = Dialogs.Prompt(this, L.T("이름 바꾸기"), L.T("새 이름:"), d.Name);
        if (!string.IsNullOrWhiteSpace(name) && Try(() => _core.Do("docs.rename", new { id = d.Id, name }))) ReloadDocs();
    }

    private void Trash_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (InTrash) { DeleteForever_Click(s, e); return; }
        if (ids.Length == 0) return;
        if (Try(() => _core.Do("docs.trash", new { ids }))) { ReloadDocs(); BuildTree(); Status(L.F("{0}개 항목을 휴지통으로 이동 (Ctrl+Z로 되돌리기)", ids.Length)); }
    }

    private void Restore_Click(object s, RoutedEventArgs e)
    {
        if (Try(() => _core.Do("docs.restore", new { ids = SelectedIds() }))) ReloadDocs();
    }

    private void Undo_Click(object s, RoutedEventArgs e)
    {
        string? label = null;
        if (Try(() => label = _core.Undo())) { ReloadDocs(); BuildTree(); Status(label is null ? L.T("되돌릴 작업이 없습니다.") : L.F("실행취소: {0}", label)); }
    }

    private void Redo_Click(object s, RoutedEventArgs e)
    {
        string? label = null;
        if (Try(() => label = _core.Redo())) { ReloadDocs(); BuildTree(); Status(label is null ? L.T("다시 실행할 작업이 없습니다.") : L.F("다시실행: {0}", label)); }
    }

    private async void Ocr_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        if (_core.Status().Ocr)
        {
            int n = 0;
            foreach (var id in ids) Try(() => n += _core.Call<int>("ocr.document", new { id }));
            Status(L.F("OCR 대기열에 {0}페이지 추가 (Tesseract)", n));
        }
        else
        {
            var pages = ids.SelectMany(id => _core.Pages(id)).ToList();
            if (await TryAsync(async () => Status(L.F("Windows OCR 완료: {0}페이지 — 왼쪽 [OCR 저장소]에 저장되었습니다", await WindowsOcr.RecognizeAsync(_core, pages))), L.F("Windows OCR: {0}페이지 처리 중…", pages.Count)))
                AfterOcr();
        }
    }

    /// <summary>
    /// "FastDesk로 인쇄": the selected items are printed exactly as displayed (annotations,
    /// masking, rotation, crop, page numbers burned in) and the printout appears on the current
    /// desk next to the original — binders come out as a binder of the same documents.
    /// </summary>
    private async void PrintToDesk_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) { Status(L.T("인쇄할 문서를 선택하세요.")); return; }
        long? folder = _view == ViewKind.Folder && _folderId != _sys.Trash ? _folderId : null;
        var printed = new List<long>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await TryAsync(async () =>
        {
            foreach (var id in ids)
                printed.Add(await _core.CallAsync<long>("docs.print_to_desk", new { id, folder }));
        }, L.F("FastDesk로 인쇄 중… ({0}개)", ids.Length));
        if (printed.Count == 0) return;
        if (_view == ViewKind.Folder) ReloadDocs();
        Desk.Select(printed);
        BuildTree();
        Status(L.F("FastDesk로 인쇄 완료: PDF {0}개를 데스크에 놓았습니다 ({1} ms) — Ctrl+Z로 취소", ids.Length, sw.ElapsedMilliseconds));
    }

    /// <summary>
    /// 용지 바꾸기 (A4 ↔ A3, pair set in Settings): each selected document is printed onto the other
    /// paper of the pair — scaled to fit, annotations burned in — as a new PDF next to the original.
    /// </summary>
    private async void PaperSwap_Click(object s, RoutedEventArgs e)
    {
        var docs = Desk.SelectedDocs.ToList();
        if (docs.Count == 0) { Status(L.T("용지를 바꿀 문서를 선택하세요.")); return; }
        long? folder = _view == ViewKind.Folder && _folderId != _sys.Trash ? _folderId : null;
        var made = new List<long>();
        var names = new List<string>();
        await TryAsync(async () =>
        {
            foreach (var d in docs)
            {
                var p = PaperSwap.TargetFor(_core, d);
                made.Add(await _core.CallAsync<long>("docs.print_on_paper", new { id = d.Id, folder, @short = p.Short, @long = p.Long, name = p.Name }));
                if (!names.Contains(p.Name)) names.Add(p.Name);
            }
        }, L.F("용지를 바꾸는 중… ({0}개)", docs.Count));
        if (made.Count == 0) return;
        if (_view == ViewKind.Folder) ReloadDocs();
        Desk.Select(made);
        BuildTree();
        Status(L.F("{0} 용지로 바꾼 PDF {1}개를 캔버스에 놓았습니다 — Ctrl+Z로 취소", string.Join(" · ", names), made.Count));
    }

    /// <summary>Print to a physical/system printer via a flattened temp PDF and the shell "print" verb.</summary>
    private async void PrintToPrinter_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        var dir = Path.Combine(Path.GetTempPath(), "FastDeskPrint");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, ViewerWindow.DeskFileName(Desk.SelectedDocs.First().Name) + $"-{DateTime.Now:HHmmss}.pdf");
        if (!await TryAsync(() => _core.DoAsync("export.pdf", new { ids, path, mode = "flatten" }), L.T("인쇄용 PDF 만드는 중…"))) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true, Verb = "print" });
            Status(L.T("기본 프린터로 인쇄를 보냈습니다."));
        }
        catch (Exception ex)
        {
            // No PDF handler registered for "print": open it so the user can print from the viewer.
            Status(L.T("인쇄 동사를 지원하는 PDF 프로그램이 없어 PDF를 엽니다: ") + ex.Message, error: true);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
    }

    private async void ExportPdf_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) { Status(L.T("내보낼 문서를 선택하세요.")); return; }
        var first = Desk.SelectedDocs.First().Name;
        var dlg = new SaveFileDialog { Filter = "PDF|*.pdf", FileName = ViewerWindow.DeskFileName(first) + ".pdf" };
        if (dlg.ShowDialog(this) != true) return;
        var r = MessageBox.Show(this, L.T("주석을 편집 가능한 PDF 주석으로 유지할까요?\n예 = 편집 가능 · 아니요 = 페이지에 병합(플래튼)"), L.T("PDF 내보내기"), MessageBoxButton.YesNoCancel);
        if (r == MessageBoxResult.Cancel) return;
        var mode = r == MessageBoxResult.Yes ? "editable" : "flatten";
        if (await TryAsync(() => _core.DoAsync("export.pdf", new { ids, path = dlg.FileName, mode }), L.T("PDF 내보내는 중…")))
            Status(L.T("PDF 저장: ") + dlg.FileName);
    }

    private async void ExportImages_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        var dlg = new OpenFolderDialog { Title = L.T("이미지를 저장할 폴더") };
        if (dlg.ShowDialog(this) != true) return;
        var fmt = Dialogs.Prompt(this, L.T("이미지 내보내기"), L.T("형식 (png / jpeg / tiff):"), "png")?.Trim().ToLowerInvariant();
        if (fmt is null) return;
        if (fmt is "jpg") fmt = "jpeg";
        if (fmt is "tif") fmt = "tiff";
        if (fmt is not ("png" or "jpeg" or "tiff")) { MessageBox.Show(this, L.T("png, jpeg, tiff 중 하나를 입력하세요.")); return; }
        var dpi = Dialogs.PromptInt(this, L.T("이미지 내보내기"), L.T("해상도 (dpi):"), 200, 36) ?? 200;
        List<string> files = new();
        if (await TryAsync(async () => files = await _core.CallAsync<List<string>>("export.images", new { ids, dir = dlg.FolderName, format = fmt, dpi = (double)dpi }), L.T("이미지 내보내는 중…")))
            Status(L.F("{0}개 이미지 저장: {1}", files.Count, dlg.FolderName));
    }

    private async void SavePackage_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        var dlg = new SaveFileDialog { Filter = L.T("FastDesk 패키지|*.fdesk"), FileName = ViewerWindow.DeskFileName(Desk.SelectedDocs.First().Name) + ".fdesk" };
        if (dlg.ShowDialog(this) != true) return;
        if (await TryAsync(() => _core.DoAsync("package.save", new { ids, path = dlg.FileName }), L.T("패키지 저장 중…")))
            Status(L.T(".fdesk 저장: ") + dlg.FileName);
    }

    private async Task RestorePackage(string path)
    {
        List<long> ids = new();
        if (await TryAsync(async () => ids = await _core.CallAsync<List<long>>("package.restore", new { path, folder = TargetFolder() }), L.T("패키지 여는 중…")))
        {
            ReloadDocs();
            Desk.Select(ids);
            BuildTree();
            Status(L.F(".fdesk 복원: {0}개 항목", ids.Count));
        }
    }

    private async void OpenPackage_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = L.T("FastDesk 패키지|*.fdesk;*.fdb") };
        if (dlg.ShowDialog(this) == true) await RestorePackage(dlg.FileName);
    }

    private void NewFolder_Click(object s, RoutedEventArgs e)
    {
        long parent = _view == ViewKind.Folder && _folders.FirstOrDefault(f => f.Id == _folderId)?.Kind is "workspace" or "user" ? _folderId : _sys.Workspace;
        var name = Dialogs.Prompt(this, L.T("새 폴더"), L.T("폴더 이름:"), L.T("새 폴더"));
        if (string.IsNullOrWhiteSpace(name)) return;
        long id = 0;
        if (Try(() => id = _core.CreateFolder(parent, name))) { BuildTree(); SelectTreeTag(("folder", id)); }
    }

    private void NewLinkFolder_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L.T("링크할 폴더") };
        if (dlg.ShowDialog(this) != true) return;
        if (Try(() => _core.CreateFolder(_sys.Links, Path.GetFileName(dlg.FolderName.TrimEnd('\\')), dlg.FolderName))) BuildTree();
    }

    private void RenameFolder_Click(object s, RoutedEventArgs e)
    {
        if (_view == ViewKind.Tag || _folders.FirstOrDefault(f => f.Id == _folderId) is not { Kind: "user" or "link" } f) return;
        var name = Dialogs.Prompt(this, L.T("폴더 이름 바꾸기"), L.T("새 이름:"), f.Name);
        if (!string.IsNullOrWhiteSpace(name) && Try(() => _core.Do("folders.rename", new { id = f.Id, name }))) BuildTree();
    }

    private void DeleteFolder_Click(object s, RoutedEventArgs e)
    {
        if (_view == ViewKind.Tag || _folders.FirstOrDefault(f => f.Id == _folderId) is not { Kind: "user" or "link" } f) return;
        if (MessageBox.Show(this, L.F("'{0}' 폴더를 삭제할까요? 안의 문서는 휴지통으로 이동합니다.", f.Name), "FastDesk", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        if (Try(() => _core.Do("folders.delete", new { id = f.Id })))
        {
            _folderId = _sys.Workspace;
            _view = ViewKind.Folder;
            BuildTree();
            ReloadDocs();
        }
    }

    private void EmptyTrash_Click(object s, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, L.T("휴지통을 비울까요? 이 작업은 원본 파일까지 영구 삭제합니다."), "FastDesk", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        if (Try(() => _core.Call<long>("trash.empty"))) { ReloadDocs(); BuildTree(); }
    }

    private async void ImportLinked_Click(object s, RoutedEventArgs e)
    {
        var xdw = LinkList.SelectedItems.Cast<LinkEntry>().Where(x => !x.IsDir && IsDocuWorks(x.Path)).Select(x => x.Path).ToList();
        if (xdw.Count > 0) ConvertDocuWorks(xdw);
        var picked = LinkList.SelectedItems.Cast<LinkEntry>().Where(x => !x.IsDir && x.Supported).ToList();
        if (picked.Count == 0 && xdw.Count > 0) return;
        if (picked.Count == 0)
        {
            Status(L.T("가져올 PDF · 그림 파일을 고르세요."));
            return;
        }
        var from = picked.Select(x => (x.Name, LinkList.ItemContainerGenerator.ContainerFromItem(x) as FrameworkElement)).ToList();
        ImportResult? r = null;
        if (await TryAsync(async () => r = await _core.CallAsync<ImportResult>("import.files", new { paths = picked.Select(x => x.Path).ToArray(), folder = _sys.Workspace }), L.T("가져오는 중…")))
        {
            FlyToWorkspace(from);
            Status(L.F("작업 공간으로 {0}개 문서를 가져왔습니다.", r!.Ids.Count));
        }
    }

    private void Settings_Click(object s, RoutedEventArgs e)
    {
        new SettingsWindow(_core, _folders) { Owner = this }.ShowDialog();
        BuildTree();
        UprightBox.IsChecked = AutoUpright; // the same setting is also in Settings → 일반
        ShowTab(_tab);
    }

    private void Exit_Click(object s, RoutedEventArgs e) => Close();

    // ------------------------------------------------------------------ help

    private void Help_Click(object s, RoutedEventArgs e) => HelpWindow.ShowFor(this);

    private void About_Click(object s, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void Homepage_Click(object s, RoutedEventArgs e) => AboutWindow.OpenHomepage();
    private void SelectAll_Click(object s, RoutedEventArgs e) => Desk.SelectAll();
    private void ZoomFit_Click(object s, RoutedEventArgs e) => Desk.ZoomToFit();
    private void ZoomIn_Click(object s, RoutedEventArgs e) => Desk.ZoomBy(1.25f);
    private void ZoomOut_Click(object s, RoutedEventArgs e) => Desk.ZoomBy(0.8f);

    // ------------------------------------------------------------------ search

    private void FocusSearch(object s, RoutedEventArgs e) { SearchBox.Focus(); SearchBox.SelectAll(); }

    private void SearchBox_TextChanged(object s, TextChangedEventArgs e) =>
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Search_Click(sender, e);
        if (e.Key == Key.Escape) CloseResults_Click(sender, e);
    }

    private void Search_Click(object s, RoutedEventArgs e)
    {
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        List<SearchHit> hits = new();
        if (!Try(() => hits = _core.Search(q))) return;
        var field = new Dictionary<string, string> { ["name"] = L.T("파일명"), ["tag"] = L.T("태그"), ["ocr"] = L.T("본문") };
        ResultsList.ItemsSource = hits.Select(h => new ResultRow(h,
            h.PageIndex is { } pi ? $"{h.DocName}  · p.{pi + 1}" : h.DocName,
            $"[{field.GetValueOrDefault(h.Field, h.Field)}] {h.Snippet}")).ToList();
        ResultsTitle.Text = L.F("'{0}' — {1}건 ({2:0.0} ms)", q, hits.Count, sw.Elapsed.TotalMilliseconds);
        ResultsPanel.Visibility = Visibility.Visible;
    }

    private void CloseResults_Click(object s, RoutedEventArgs e) => ResultsPanel.Visibility = Visibility.Collapsed;

    private void Result_Selected(object s, SelectionChangedEventArgs e)
    {
        if (ResultsList.SelectedItem is not ResultRow r) return;
        try
        {
            var d = _core.Document(r.Hit.DeskDocId);
            if (d.FolderId is { } f && (_view != ViewKind.Folder || _folderId != f)) SelectTreeTag(("folder", f));
            Desk.Reveal(d.Id);
        }
        catch (CoreException) { }
    }

    private void Result_Open(object s, MouseButtonEventArgs e)
    {
        if (ResultsList.SelectedItem is ResultRow r) OpenViewer(r.Hit.DeskDocId, (int)(r.Hit.PageIndex ?? 0));
    }
}
