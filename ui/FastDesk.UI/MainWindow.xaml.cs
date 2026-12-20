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

    private enum ViewKind { Folder, Tag, Link }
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
        _tiles = new TileImages(_core, capacity: 1500);
        Desk.Attach(_tiles);
        Desk.OpenRequested += d => OpenViewer(d.Id, 0);
        Desk.MoveCommitted += moves =>
        {
            if (_view != ViewKind.Folder) { ReloadDocs(); return; }
            Try(() => _core.Do("docs.set_positions", new { moves = moves.Select(m => new object[] { m.Id, m.X, m.Y }) }));
        };
        Desk.BindRequested += (ids, target) =>
        {
            if (_view != ViewKind.Folder) return;
            Try(() => _core.Call<long>("docs.bind", new { ids = new[] { target }.Concat(ids).ToArray() }));
            ReloadDocs();
            Status($"{ids.Count + 1}개 문서를 묶었습니다.");
        };
        Desk.FilesDropped += (files, at, binder) => ImportFiles(files, new[] { (double)at.X, at.Y }, binder);
        Desk.DragOutRequested += DragCardsOut;
        Desk.SelectionChanged += () => Status(Desk.Selected.Count > 0 ? $"{Desk.Selected.Count}개 선택" : "");
        Desk.ContextRequested += (doc, pt) => ShowCardMenu(doc);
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
            _poll.Start();
            _statusTimer.Start();
            RefreshEngineStatus();
            Dispatcher.BeginInvoke(SetUpPrinter, DispatcherPriority.ApplicationIdle);
        };
    }

    // ------------------------------------------------------------------ helpers

    private void Status(string s, bool error = false)
    {
        StatusText.Text = s;
        StatusText.Foreground = error ? Brushes.Firebrick : Brushes.Black;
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
            EngineText.Text = $"엔진 {FastDeskCore.Version} · PDFium {(s.Pdfium ? "✓" : "✗")} · OCR {ocr} · 타일 캐시 {s.Tiles.L1Bytes >> 20}/{s.Tiles.L1Capacity >> 20} MB · 대기 {s.Tiles.Queued + s.TextPending}";
        }
        catch (CoreException) { }
    }

    private void PollEvents()
    {
        List<CoreEvent> events;
        try { events = _core.PollEvents(); }
        catch (CoreException) { return; }
        bool reload = false;
        foreach (var e in events)
        {
            switch (e.Type)
            {
                case "tile_ready" when e.Blob is not null:
                    _tiles.OnTileReady(e.Blob, e.Page ?? 0);
                    if (e.Level == 0) _needsRedraw = true;
                    break;
                case "document_imported":
                    if (_view == ViewKind.Folder && e.FolderId == _folderId) reload = true;
                    if (e.Source == "print") break; // FastDesk로 인쇄: handled by PrintToDesk_Click
                    if (e.Source == "printer")
                    {
                        var where = _folders.FirstOrDefault(f => f.Id == e.FolderId) is { } tf
                            ? tf.Kind switch { "workspace" => "작업 공간", "inbox" => "수신함", _ => tf.Name } : "";
                        Status($"인쇄 도착: {e.Name} → {where} 인쇄 묶음 ({e.ElapsedMs:0} ms)");
                        FlashTaskbar();
                    }
                    else Status($"가져옴: {e.Name} ({e.ElapsedMs:0} ms)");
                    break;
                case "changed":
                    reload = true;
                    if (e.What is "inbox" or "desk") BuildTree();
                    break;
                case "error":
                    Status(e.Message ?? "error", error: true);
                    break;
            }
            EventHub.Raise(e);
        }
        if (reload) ReloadDocs();
        if (_needsRedraw)
        {
            _needsRedraw = false;
            Desk.InvalidateVisual();
        }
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
                var b = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 0, 6, 1), Background = (Brush)FindResource("AccentSoft"), Margin = new Thickness(6, 0, 4, 0) };
                b.Child = new TextBlock { Text = badge, FontSize = 11, Foreground = (Brush)FindResource("Accent") };
                DockPanel.SetDock(b, Dock.Right);
                row.Children.Add(b);
            }
            row.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, Foreground = (Brush)FindResource("Accent"), Width = 22, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = header, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            return new TreeViewItem { Header = row, Tag = tag, IsExpanded = true };
        }
        void AddChildren(TreeViewItem parent, long parentId)
        {
            foreach (var f in _folders.Where(f => f.ParentId == parentId && f.Kind == "user"))
            {
                var n = Node(f.Name, ("folder", f.Id), "\uE8B7");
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
                    var n = Node("작업 공간", ("folder", f.Id), "\uE80F");
                    AddChildren(n, f.Id);
                    FolderTree.Items.Add(n);
                    break;
                }
                case "inbox":
                {
                    int count = 0;
                    try { count = _core.Documents(f.Id).Count; } catch (CoreException) { }
                    FolderTree.Items.Add(Node("가상 프린터 수신함", ("folder", f.Id), "\uE749", count > 0 ? count.ToString() : null));
                    break;
                }
                case "link":
                {
                    var n = Node("링크 폴더", ("none", 0L), "\uE71B");
                    foreach (var l in _folders.Where(x => x.ParentId == f.Id && x.Kind == "link"))
                        n.Items.Add(Node(l.Name, ("link", l.Id), "\uE8B7"));
                    FolderTree.Items.Add(n);
                    break;
                }
                case "tags":
                {
                    var n = Node("태그", ("none", 0L), "\uE8EC");
                    foreach (var t in _core.Tags())
                        n.Items.Add(Node(t.Name, ("tag", t.Name), "\uE8EC", t.Count.ToString()));
                    FolderTree.Items.Add(n);
                    break;
                }
                case "trash":
                    FolderTree.Items.Add(Node("휴지통", ("folder", f.Id), "\uE74D"));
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
        switch (tag)
        {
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

    /// <summary>Jobs printed to the FastDesk printer land on the desk currently shown.</summary>
    private void RememberPrintTarget()
    {
        if (_view != ViewKind.Folder || _folderId == _sys.Trash || _printTarget == _folderId) return;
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
                    "FastDesk 가상 프린터를 설치할까요?\n\n설치하면 브라우저·엑셀 등 모든 프로그램의 인쇄 창에 \"FastDesk\"가 나타나고, " +
                    "인쇄한 문서가 지금 보고 있는 데스크에 인쇄 묶음으로 들어옵니다.\n(관리자 확인 창이 한 번 표시됩니다)",
                    "FastDesk 프린터", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            await InstallPrinter();
        }
        catch (Exception ex) { Status("프린터 설정: " + ex.Message, error: true); }
    }

    private async Task InstallPrinter()
    {
        Status("FastDesk 프린터 설치 중… (관리자 확인 창에서 '예'를 눌러 주세요)");
        bool ok = false;
        try { ok = await PrinterSetup.InstallAsync(_core.Status().InboxDir); }
        catch (Exception ex) { Status(ex.Message, error: true); }
        if (ok) Status("FastDesk 프린터 설치 완료 — 다른 프로그램의 인쇄 창에서 \"FastDesk\"를 선택하세요.");
        else MessageBox.Show(this, "프린터를 설치하지 못했습니다.\n관리자 권한을 허용했는지 확인하세요. (로그: %TEMP%\\FastDeskPrinter.log)", "FastDesk");
    }

    private async void InstallPrinter_Click(object s, RoutedEventArgs e) => await InstallPrinter();

    private void ReloadDocs(bool keepSelection = true)
    {
        RememberPrintTarget();
        LinkPanel.Visibility = _view == ViewKind.Link ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            switch (_view)
            {
                case ViewKind.Folder:
                    Desk.SetDocuments(_core.Documents(_folderId), keepSelection);
                    CurrentFolderLabel.Text = _folders.FirstOrDefault(f => f.Id == _folderId) is { } f
                        ? f.Kind switch { "workspace" => "작업 공간", "inbox" => "가상 프린터 수신함", "trash" => "휴지통", _ => f.Name }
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
    }

    private long TargetFolder() => _view == ViewKind.Folder && _folderId != _sys.Trash ? _folderId : _sys.Workspace;

    // ------------------------------------------------------------------ desk keyboard / context menu

    private void Desk_KeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        switch (e.Key)
        {
            case Key.Delete: Trash_Click(this, e); e.Handled = true; break;
            case Key.F2: Rename_Click(this, e); e.Handled = true; break;
            case Key.A when ctrl: Desk.SelectAll(); e.Handled = true; break;
            case Key.Enter: Open_Click(this, e); e.Handled = true; break;
            case Key.OemPlus when ctrl: Desk.ZoomBy(1.2f); e.Handled = true; break;
            case Key.OemMinus when ctrl: Desk.ZoomBy(1 / 1.2f); e.Handled = true; break;
        }
    }

    private void ShowCardMenu(DeskDocument? doc)
    {
        var m = new ContextMenu();
        void Item(string h, RoutedEventHandler a, bool enabled = true)
        {
            var mi = new MenuItem { Header = h, IsEnabled = enabled };
            mi.Click += a;
            m.Items.Add(mi);
        }
        if (doc is null)
        {
            Item("가져오기…", Import_Click);
            Item("격자 정렬", ArrangeGrid_Click);
            Item("겹치기", ArrangeStack_Click);
            Item("전체 보기", ZoomFit_Click);
        }
        else
        {
            bool inTrash = _view == ViewKind.Folder && _folderId == _sys.Trash;
            Item("열기", Open_Click);
            Item("이름 바꾸기", Rename_Click);
            m.Items.Add(new Separator());
            var print = new MenuItem { Header = "인쇄", IsEnabled = !inTrash };
            var toDesk = new MenuItem { Header = "FastDesk로 인쇄 (데스크에 묶음으로)" };
            toDesk.Click += PrintToDesk_Click;
            var toPrinter = new MenuItem { Header = "기본 프린터로 인쇄…" };
            toPrinter.Click += PrintToPrinter_Click;
            print.Items.Add(toDesk);
            print.Items.Add(toPrinter);
            m.Items.Add(print);
            m.Items.Add(new Separator());
            Item("묶기", Bind_Click, Desk.Selected.Count > 1);
            Item("풀기", Unbind_Click, doc.IsBinder);
            Item("하나로 합치기", Merge_Click, Desk.Selected.Count > 1 || doc.IsBinder);
            Item("N쪽씩 분할…", SplitEvery_Click, !doc.IsBinder);
            Item("오른쪽으로 회전", RotateR_Click);
            Item("왼쪽으로 회전", RotateL_Click);
            Item("태그…", Tag_Click);
            Item("다른 폴더로 이동…", MoveToFolder_Click);
            m.Items.Add(new Separator());
            Item("PDF 내보내기…", ExportPdf_Click);
            Item("이미지 내보내기…", ExportImages_Click);
            Item(".fdesk 저장…", SavePackage_Click);
            Item("OCR 실행", Ocr_Click);
            m.Items.Add(new Separator());
            if (inTrash) Item("복원", Restore_Click);
            else Item("휴지통으로", Trash_Click);
        }
        m.IsOpen = true;
    }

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
    }

    private async void ImportFiles(string[] files, double[]? pos, long? intoBinder = null)
    {
        var packages = files.Where(f => f.EndsWith(".fdesk", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var p in packages) await RestorePackage(p);
        var docs = files.Except(packages).ToArray();
        if (docs.Length == 0) return;
        ImportResult? r = null;
        await TryAsync(async () => r = await _core.CallAsync<ImportResult>("import.files", new { paths = docs, folder = TargetFolder(), pos }), $"{docs.Length}개 파일 가져오는 중…");
        if (r is null) return;
        if (intoBinder is { } b && r.Ids.Count > 0 && Try(() => _core.Do("docs.add_to_binder", new { binder = b, ids = r.Ids })))
        {
            ReloadDocs();
            Desk.Select(new[] { b });
            Status($"{r.Ids.Count}개 문서를 묶음에 추가했습니다.");
            return;
        }
        ReloadDocs();
        Desk.Select(r.Ids);
        Status(r.Errors.Count == 0 ? $"{r.Ids.Count}개 문서를 가져왔습니다." : $"가져오기 오류: {string.Join("; ", r.Errors)}", r.Errors.Count > 0);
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
        Status("끌어서 내보낼 파일 만드는 중…");
        try
        {
            foreach (var d in docs)
            {
                var stem = ViewerWindow.DeskFileName(d.Name);
                var name = stem;
                for (int n = 2; !used.Add(name); n++) name = $"{stem} ({n})";
                var path = Path.Combine(dir, name + (package ? ".fdesk" : ".pdf"));
                if (package) await _core.DoAsync("package.save", new { ids = new[] { d.Id }, path });
                else await _core.DoAsync("export.pdf", new { ids = new[] { d.Id }, path, mode = "flatten" });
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
            Status($"파일을 만들었습니다: {dir}");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
            return;
        }
        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, files.ToArray());
        data.SetData("FastDesk.Cards", ids.ToArray());
        var result = DragDrop.DoDragDrop(Desk, data, DragDropEffects.Copy);
        Status(result == DragDropEffects.Copy ? $"{files.Count}개 파일을 복사했습니다 ({(package ? ".fdesk" : "PDF")})." : "");
    }

    private void Import_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Filter = "문서|*.pdf;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.bmp;*.gif;*.webp;*.fdesk|모든 파일|*.*" };
        if (dlg.ShowDialog(this) == true) ImportFiles(dlg.FileNames, null);
    }

    private async void Scan_Click(object s, RoutedEventArgs e)
    {
        var scanner = new WiaScanner();
        if (!scanner.IsAvailable) { MessageBox.Show(this, "WIA 스캐너를 사용할 수 없습니다."); return; }
        IReadOnlyList<string> files;
        try { files = scanner.Acquire(new WindowInteropHelper(this).Handle); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "스캔"); return; }
        if (files.Count == 0) return;
        bool ocr = MessageBox.Show(this, "스캔한 문서에 OCR을 실행할까요?", "스캔", MessageBoxButton.YesNo) == MessageBoxResult.Yes;
        long id = 0;
        await TryAsync(async () => id = await _core.CallAsync<long>("import.scan", new { paths = files, name = $"Scan {DateTime.Now:yyyy-MM-dd HH-mm}", auto_ocr = ocr && _core.Status().Ocr }), "스캔 문서 가져오는 중…");
        if (id != 0 && ocr && !_core.Status().Ocr)
            await TryAsync(() => WindowsOcr.RecognizeAsync(_core, _core.Pages(id)), "Windows OCR 처리 중…");
        SelectTreeTag(("folder", _sys.Inbox));
        Status("스캔 문서를 수신함에 추가했습니다.");
    }

    private void Bind_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length < 2) { Status("묶을 문서를 2개 이상 선택하세요."); return; }
        var name = Dialogs.Prompt(this, "묶기", "바인더 이름:", Desk.SelectedDocs.First().Name);
        if (name is null) return;
        long b = 0;
        if (Try(() => b = _core.Call<long>("docs.bind", new { ids, name }))) { ReloadDocs(); Desk.Select(new[] { b }); }
    }

    private void Unbind_Click(object s, RoutedEventArgs e)
    {
        var binders = Desk.SelectedDocs.Where(d => d.IsBinder).Select(d => d.Id).ToList();
        var released = new List<long>();
        foreach (var b in binders) Try(() => released.AddRange(_core.Call<List<long>>("docs.unbind", new { id = b })));
        ReloadDocs();
        Desk.Select(released);
    }

    private void Merge_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        long m = 0;
        if (Try(() => m = _core.Call<long>("docs.merge", new { ids }))) { ReloadDocs(); Desk.Select(new[] { m }); }
    }

    private void SplitEvery_Click(object s, RoutedEventArgs e)
    {
        var docs = Desk.SelectedDocs.Where(d => !d.IsBinder).ToList();
        if (docs.Count == 0) return;
        if (Dialogs.PromptInt(this, "분할", "몇 페이지마다 나눌까요?", 1) is not { } n) return;
        foreach (var d in docs) Try(() => _core.Call<List<long>>("docs.split_every", new { id = d.Id, n }));
        ReloadDocs();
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
        var t = Dialogs.Prompt(this, "태그", "추가할 태그 (앞에 '-'를 붙이면 제거):", "");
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

    private void Rename_Click(object s, RoutedEventArgs e)
    {
        var d = Desk.SelectedDocs.FirstOrDefault();
        if (d is null) return;
        var name = Dialogs.Prompt(this, "이름 바꾸기", "새 이름:", d.Name);
        if (!string.IsNullOrWhiteSpace(name) && Try(() => _core.Do("docs.rename", new { id = d.Id, name }))) ReloadDocs();
    }

    private void Trash_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0 || (_view == ViewKind.Folder && _folderId == _sys.Trash)) return;
        if (Try(() => _core.Do("docs.trash", new { ids }))) { ReloadDocs(); BuildTree(); Status($"{ids.Length}개 항목을 휴지통으로 이동 (Ctrl+Z로 되돌리기)"); }
    }

    private void Restore_Click(object s, RoutedEventArgs e)
    {
        if (Try(() => _core.Do("docs.restore", new { ids = SelectedIds() }))) ReloadDocs();
    }

    private void Undo_Click(object s, RoutedEventArgs e)
    {
        string? label = null;
        if (Try(() => label = _core.Undo())) { ReloadDocs(); BuildTree(); Status(label is null ? "되돌릴 작업이 없습니다." : $"실행취소: {label}"); }
    }

    private void Redo_Click(object s, RoutedEventArgs e)
    {
        string? label = null;
        if (Try(() => label = _core.Redo())) { ReloadDocs(); BuildTree(); Status(label is null ? "다시 실행할 작업이 없습니다." : $"다시실행: {label}"); }
    }

    private async void Ocr_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        if (_core.Status().Ocr)
        {
            int n = 0;
            foreach (var id in ids) Try(() => n += _core.Call<int>("ocr.document", new { id }));
            Status($"OCR 대기열에 {n}페이지 추가 (Tesseract)");
        }
        else
        {
            var pages = ids.SelectMany(id => _core.Pages(id)).ToList();
            await TryAsync(async () => Status($"Windows OCR 완료: {await WindowsOcr.RecognizeAsync(_core, pages)}페이지"), $"Windows OCR: {pages.Count}페이지 처리 중…");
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
        if (ids.Length == 0) return;
        long? folder = _view == ViewKind.Folder && _folderId != _sys.Trash ? _folderId : null;
        var printed = new List<long>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await TryAsync(async () =>
        {
            foreach (var id in ids)
                printed.Add(await _core.CallAsync<long>("docs.print_to_desk", new { id, folder }));
        }, $"FastDesk로 인쇄 중… ({ids.Length}개)");
        if (printed.Count == 0) return;
        if (_view == ViewKind.Folder) ReloadDocs();
        Desk.Select(printed);
        BuildTree();
        Status($"FastDesk로 인쇄 완료: 인쇄 묶음에 {ids.Length}개 추가 ({sw.ElapsedMilliseconds} ms) — Ctrl+Z로 취소");
    }

    /// <summary>Print to a physical/system printer via a flattened temp PDF and the shell "print" verb.</summary>
    private async void PrintToPrinter_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        var dir = Path.Combine(Path.GetTempPath(), "FastDeskPrint");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, ViewerWindow.DeskFileName(Desk.SelectedDocs.First().Name) + $"-{DateTime.Now:HHmmss}.pdf");
        if (!await TryAsync(() => _core.DoAsync("export.pdf", new { ids, path, mode = "flatten" }), "인쇄용 PDF 만드는 중…")) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true, Verb = "print" });
            Status("기본 프린터로 인쇄를 보냈습니다.");
        }
        catch (Exception ex)
        {
            // No PDF handler registered for "print": open it so the user can print from the viewer.
            Status("인쇄 동사를 지원하는 PDF 프로그램이 없어 PDF를 엽니다: " + ex.Message, error: true);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
    }

    private async void ExportPdf_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) { Status("내보낼 문서를 선택하세요."); return; }
        var first = Desk.SelectedDocs.First().Name;
        var dlg = new SaveFileDialog { Filter = "PDF|*.pdf", FileName = ViewerWindow.DeskFileName(first) + ".pdf" };
        if (dlg.ShowDialog(this) != true) return;
        var r = MessageBox.Show(this, "주석을 편집 가능한 PDF 주석으로 유지할까요?\n예 = 편집 가능 · 아니요 = 페이지에 병합(플래튼)", "PDF 내보내기", MessageBoxButton.YesNoCancel);
        if (r == MessageBoxResult.Cancel) return;
        var mode = r == MessageBoxResult.Yes ? "editable" : "flatten";
        if (await TryAsync(() => _core.DoAsync("export.pdf", new { ids, path = dlg.FileName, mode }), "PDF 내보내는 중…"))
            Status("PDF 저장: " + dlg.FileName);
    }

    private async void ExportImages_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        var dlg = new OpenFolderDialog { Title = "이미지를 저장할 폴더" };
        if (dlg.ShowDialog(this) != true) return;
        var fmt = Dialogs.Prompt(this, "이미지 내보내기", "형식 (png / jpeg / tiff):", "png")?.Trim().ToLowerInvariant();
        if (fmt is null) return;
        if (fmt is "jpg") fmt = "jpeg";
        if (fmt is "tif") fmt = "tiff";
        if (fmt is not ("png" or "jpeg" or "tiff")) { MessageBox.Show(this, "png, jpeg, tiff 중 하나를 입력하세요."); return; }
        var dpi = Dialogs.PromptInt(this, "이미지 내보내기", "해상도 (dpi):", 200, 36) ?? 200;
        List<string> files = new();
        if (await TryAsync(async () => files = await _core.CallAsync<List<string>>("export.images", new { ids, dir = dlg.FolderName, format = fmt, dpi = (double)dpi }), "이미지 내보내는 중…"))
            Status($"{files.Count}개 이미지 저장: {dlg.FolderName}");
    }

    private async void SavePackage_Click(object s, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0) return;
        var dlg = new SaveFileDialog { Filter = "FastDesk 패키지|*.fdesk", FileName = ViewerWindow.DeskFileName(Desk.SelectedDocs.First().Name) + ".fdesk" };
        if (dlg.ShowDialog(this) != true) return;
        if (await TryAsync(() => _core.DoAsync("package.save", new { ids, path = dlg.FileName }), "패키지 저장 중…"))
            Status(".fdesk 저장: " + dlg.FileName);
    }

    private async Task RestorePackage(string path)
    {
        List<long> ids = new();
        if (await TryAsync(async () => ids = await _core.CallAsync<List<long>>("package.restore", new { path, folder = TargetFolder() }), "패키지 여는 중…"))
        {
            ReloadDocs();
            Desk.Select(ids);
            BuildTree();
            Status($".fdesk 복원: {ids.Count}개 항목");
        }
    }

    private async void OpenPackage_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "FastDesk 패키지|*.fdesk;*.fdb" };
        if (dlg.ShowDialog(this) == true) await RestorePackage(dlg.FileName);
    }

    private void NewFolder_Click(object s, RoutedEventArgs e)
    {
        long parent = _view == ViewKind.Folder && _folders.FirstOrDefault(f => f.Id == _folderId)?.Kind is "workspace" or "user" ? _folderId : _sys.Workspace;
        var name = Dialogs.Prompt(this, "새 폴더", "폴더 이름:", "새 폴더");
        if (string.IsNullOrWhiteSpace(name)) return;
        long id = 0;
        if (Try(() => id = _core.CreateFolder(parent, name))) { BuildTree(); SelectTreeTag(("folder", id)); }
    }

    private void NewLinkFolder_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "링크할 폴더" };
        if (dlg.ShowDialog(this) != true) return;
        if (Try(() => _core.CreateFolder(_sys.Links, Path.GetFileName(dlg.FolderName.TrimEnd('\\')), dlg.FolderName))) BuildTree();
    }

    private void RenameFolder_Click(object s, RoutedEventArgs e)
    {
        if (_view == ViewKind.Tag || _folders.FirstOrDefault(f => f.Id == _folderId) is not { Kind: "user" or "link" } f) return;
        var name = Dialogs.Prompt(this, "폴더 이름 바꾸기", "새 이름:", f.Name);
        if (!string.IsNullOrWhiteSpace(name) && Try(() => _core.Do("folders.rename", new { id = f.Id, name }))) BuildTree();
    }

    private void DeleteFolder_Click(object s, RoutedEventArgs e)
    {
        if (_view == ViewKind.Tag || _folders.FirstOrDefault(f => f.Id == _folderId) is not { Kind: "user" or "link" } f) return;
        if (MessageBox.Show(this, $"'{f.Name}' 폴더를 삭제할까요? 안의 문서는 휴지통으로 이동합니다.", "FastDesk", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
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
        if (MessageBox.Show(this, "휴지통을 비울까요? 이 작업은 원본 파일까지 영구 삭제합니다.", "FastDesk", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        if (Try(() => _core.Call<long>("trash.empty"))) { ReloadDocs(); BuildTree(); }
    }

    private async void ImportLinked_Click(object s, RoutedEventArgs e)
    {
        var files = LinkList.SelectedItems.Cast<LinkEntry>().Where(x => x.Supported).Select(x => x.Path).ToArray();
        if (files.Length == 0) return;
        ImportResult? r = null;
        if (await TryAsync(async () => r = await _core.CallAsync<ImportResult>("import.files", new { paths = files, folder = _sys.Workspace }), "가져오는 중…"))
            Status($"작업 공간으로 {r!.Ids.Count}개 문서를 가져왔습니다.");
    }

    private void Settings_Click(object s, RoutedEventArgs e)
    {
        new SettingsWindow(_core, _folders) { Owner = this }.ShowDialog();
        BuildTree();
    }

    private void Exit_Click(object s, RoutedEventArgs e) => Close();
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
        var field = new Dictionary<string, string> { ["name"] = "파일명", ["tag"] = "태그", ["ocr"] = "본문" };
        ResultsList.ItemsSource = hits.Select(h => new ResultRow(h,
            h.PageIndex is { } pi ? $"{h.DocName}  · p.{pi + 1}" : h.DocName,
            $"[{field.GetValueOrDefault(h.Field, h.Field)}] {h.Snippet}")).ToList();
        ResultsTitle.Text = $"'{q}' — {hits.Count}건 ({sw.Elapsed.TotalMilliseconds:0.0} ms)";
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
