using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FastDesk.Core;
using FastDesk.UI.Controls;
using FastDesk.UI.Services;
using Microsoft.Win32;
using SkiaSharp;
using Page = FastDesk.Core.Page;

namespace FastDesk.UI;

public sealed class PageItem : INotifyPropertyChanged
{
    public required Page Page { get; set; }
    public int Index { get; set; }
    public string Label => $"{Index + 1}";
    public ImageSource? Thumb { get; set; }
    public double ThumbW { get; set; }
    public double ThumbH { get; set; }
    public double Rotation => Page.Rotation;
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}

public partial class ViewerWindow : Window
{
    private readonly FastDeskCore _core = App.Core;
    private readonly TileImages _tiles;
    private readonly long _docId;
    private List<Page> _pages = new();
    private readonly List<PageItem> _items = new();
    private int _current;
    private DeskDocument? _doc;
    private Point _dragStart;
    private bool _syncing;

    /// <summary>Added to the title, e.g. for a PC file only being looked at (not on a desk).</summary>
    public string TitleNote { get; init; } = "";

    public ViewerWindow(long docId, int startPage, TileImages tiles)
    {
        InitializeComponent();
        L.Apply(this);
        _tiles = tiles;
        _docId = docId;
        _current = startPage;
        Canvas.Attach(_core, tiles);
        Canvas.Styles = ToolStyle.Load(_core);
        Canvas.AnnotationsChanged += () => ReloadCurrent();
        Canvas.PageMenuRequested += _ => ShowPageMenu();
        Closed += (_, _) => ToolStyle.Save(_core, Canvas.Styles);
        foreach (var tb in ToolBar.Children.OfType<ToggleButton>())
        {
            var t = Enum.Parse<Tool>((string)tb.Tag);
            tb.ToolTip = $"{tb.ToolTip ?? ToolOptions.ToolName(t)}\n{L.T("우클릭: 옵션")}";
            tb.MouseRightButtonUp += (_, e) => { e.Handled = true; ShowToolOptions(t, tb); };
        }
        BuildPropsBar();
        InitStampBar();
        InitPalette();
        Closed += (_, _) => _paletteTimer.Stop();
        Canvas.RegionCopyRequested += CopyRegion;
        Canvas.CropRequested += r => Run(() => _core.Do("pages.crop", new { id = CurrentPage.Id, crop = r }), reload: true);
        Canvas.ZoomChanged += z => ZoomLabel.Text = $"{z * 100:0}%";
        Canvas.FlipRequested += d => { if (_current + d >= 0 && _current + d < _pages.Count) GoTo(_current + d); };
        EventHub.Received += OnCoreEvent;
        Closed += (_, _) => EventHub.Received -= OnCoreEvent;
        PreviewKeyDown += OnKey;
        // Ctrl + wheel zooms the page wherever the mouse is in the viewer (around the mouse when over the page)
        PreviewMouseWheel += (_, e) =>
        {
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
            var at = e.GetPosition(Canvas);
            bool over = at.X >= 0 && at.Y >= 0 && at.X <= Canvas.ActualWidth && at.Y <= Canvas.ActualHeight;
            Canvas.SetZoom(Canvas.Zoom * (float)Math.Pow(1.15, e.Delta / 120.0), over ? at : null);
            e.Handled = true;
        };
        SourceInitialized += (_, _) =>
        {
            WindowStyling.Apply(this);
            // Ctrl+wheel straight from the Windows message (MK_CONTROL), so it zooms even when
            // WPF does not see Ctrl as held (touchpad pinch, remote desktop, some mouse drivers)
            if (System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle) is { } src)
                src.AddHook(WheelHook);
        };
        Loaded += (_, _) => Reload(refit: true);
    }

    private IntPtr WheelHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_MOUSEWHEEL = 0x020A, MK_CONTROL = 0x0008;
        if (msg != WM_MOUSEWHEEL || ((long)wParam & MK_CONTROL) == 0 || !IsActive) return IntPtr.Zero;
        int delta = (short)(((long)wParam >> 16) & 0xFFFF);
        var at = Mouse.GetPosition(Canvas);
        bool over = at.X >= 0 && at.Y >= 0 && at.X <= Canvas.ActualWidth && at.Y <= Canvas.ActualHeight;
        Canvas.SetZoom(Canvas.Zoom * (float)Math.Pow(1.15, delta / 120.0), over ? at : null);
        handled = true;
        return IntPtr.Zero;
    }

    private Page CurrentPage => _pages[Math.Clamp(_current, 0, _pages.Count - 1)];

    private void OnCoreEvent(CoreEvent e)
    {
        switch (e.Type)
        {
            case "tile_ready" when e.Blob is not null:
                _tiles.OnTileReady(e.Blob, e.Page ?? 0);
                if (_stampPending.Remove(e.Blob)) BuildStampBar();
                if (e.Level == 0) UpdateThumbs();
                Canvas.InvalidateVisual();
                break;
            case "changed":
                Reload(refit: false);
                break;
        }
    }

    private void Run(Action a, bool reload)
    {
        try { a(); }
        catch (CoreException ex) { MessageBox.Show(this, ex.Message, "FastDesk"); }
        if (reload)
        {
            EventHub.Edited(); // the desk shows the new / changed cards at once
            Reload(refit: false);
        }
    }

    private void Reload(bool refit)
    {
        try
        {
            _doc = _core.Document(_docId);
            _pages = _core.Pages(_docId);
        }
        catch (CoreException)
        {
            Close(); // document deleted/merged away
            return;
        }
        if (_pages.Count == 0) { Close(); return; }
        Title = $"{_doc.Name}{TitleNote} — FastDesk";
        _syncing = true;
        var selected = PageList.SelectedItems.Cast<PageItem>().Select(i => i.Page.Id).ToHashSet();
        _items.Clear();
        for (int i = 0; i < _pages.Count; i++)
        {
            var p = _pages[i];
            double s = Math.Min(130 / p.Width, 130 / p.Height);
            _items.Add(new PageItem { Page = p, Index = i, ThumbW = p.Width * s, ThumbH = p.Height * s });
        }
        PageList.ItemsSource = null;
        PageList.ItemsSource = _items;
        foreach (var it in _items.Where(i => selected.Contains(i.Page.Id))) PageList.SelectedItems.Add(it);
        _syncing = false;
        _current = Math.Clamp(_current, 0, _pages.Count - 1);
        UpdateThumbs();
        ShowPage(refit);
    }

    private void ReloadCurrent()
    {
        if (_pages.Count == 0) return;
        Canvas.Show(CurrentPage, _core.Annotations(CurrentPage.Id), _doc?.PageNumbering, _current, _pages.Count, refit: false);
    }

    private void ShowPage(bool refit)
    {
        var p = CurrentPage;
        Canvas.Show(p, _core.Annotations(p.Id), _doc?.PageNumbering, _current, _pages.Count, refit);
        PageLabel.Text = $"{_current + 1} / {_pages.Count}";
        if (!_syncing && PageList.SelectedItems.Count <= 1)
        {
            _syncing = true;
            PageList.SelectedItem = _items[_current];
            PageList.ScrollIntoView(_items[_current]);
            _syncing = false;
        }
    }

    private void UpdateThumbs()
    {
        foreach (var it in _items)
        {
            if (it.Thumb is not null) continue;
            if (!_core.TryGetTile(it.Page.Blob, it.Page.SrcIndex, 0, 0, 0, out var rgba, out int w, out int h) || rgba is null) continue;
            for (int i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]); // RGBA → BGRA
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, rgba, w * 4);
            bmp.Freeze();
            it.Thumb = bmp;
            it.Refresh();
        }
    }

    private List<Page> SelectedPages()
    {
        var sel = PageList.SelectedItems.Cast<PageItem>().OrderBy(i => i.Index).Select(i => i.Page).ToList();
        return sel.Count > 0 ? sel : new List<Page> { CurrentPage };
    }

    private void GoTo(int i)
    {
        if (_pages.Count == 0) return;
        _current = Math.Clamp(i, 0, _pages.Count - 1);
        ShowPage(refit: false);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        // Ctrl+V with a picture on the clipboard (a copied region, or any copied image) pastes it onto
        // the page, whatever tool is chosen — it becomes a stamp only through the stamp bar
        // (붙여넣기 / 추가…). An annotation copied in the viewer still pastes as before.
        if (ctrl && e.Key == Key.V && !PageCanvas.HasClipboard && StampLibrary.ClipboardImage() is { } picture)
        {
            e.Handled = true;
            PastePicture(picture);
            return;
        }
        switch (e.Key)
        {
            case Key.PageDown: GoTo(_current + 1); e.Handled = true; break;
            case Key.PageUp: GoTo(_current - 1); e.Handled = true; break;
            case Key.Home when ctrl: GoTo(0); e.Handled = true; break;
            case Key.End when ctrl: GoTo(_pages.Count - 1); e.Handled = true; break;
            case Key.Z when ctrl: Undo_Click(this, e); e.Handled = true; break;
            case Key.Y when ctrl: Redo_Click(this, e); e.Handled = true; break;
            case Key.P when ctrl: e.Handled = true; PrintPages(); break;
            case Key.Escape when Canvas.Eyedropper is not null: Canvas.Eyedropper = null; Canvas.Cursor = null; Hint.Text = ""; e.Handled = true; break;
            case Key.Escape: SetTool(Tool.Select); break;
        }
    }

    // ------------------------------------------------------------------ page list (drag reorder)

    private void PageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || PageList.SelectedItem is not PageItem it) return;
        _current = it.Index;
        ShowPage(refit: false);
    }

    private void PageList_PreviewMouseDown(object sender, MouseButtonEventArgs e) => _dragStart = e.GetPosition(PageList);

    private void PageList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(PageList) - _dragStart;
        if (Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        var ids = SelectedPages().Select(p => p.Id).ToArray();
        DragDrop.DoDragDrop(PageList, new DataObject("fd-pages", ids), DragDropEffects.Move);
    }

    private void PageList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData("fd-pages") is not long[] ids) return;
        var target = (e.OriginalSource as FrameworkElement)?.DataContext as PageItem;
        var tp = target?.Page ?? _pages[^1];
        int index = (int)tp.Ord + (target is null ? 1 : 0);
        Run(() => _core.Do("pages.move", new { page_ids = ids, target = tp.DocId, index }), reload: true);
    }

    // ------------------------------------------------------------------ commands

    private void Prev_Click(object s, RoutedEventArgs e) => GoTo(_current - 1);
    private void Next_Click(object s, RoutedEventArgs e) => GoTo(_current + 1);
    private void ZoomIn_Click(object s, RoutedEventArgs e) => Canvas.SetZoom(Canvas.Zoom * 1.25f);
    private void ZoomOut_Click(object s, RoutedEventArgs e) => Canvas.SetZoom(Canvas.Zoom / 1.25f);
    private void FitPage_Click(object s, RoutedEventArgs e) => Canvas.FitPage();
    private void FitWidth_Click(object s, RoutedEventArgs e) => Canvas.FitWidth();

    private void Rotate(int delta) =>
        Run(() => _core.Do("pages.rotate", new { ids = SelectedPages().Select(p => p.Id).ToArray(), delta }), reload: true);
    private void RotL_Click(object s, RoutedEventArgs e) => Rotate(-90);
    private void RotR_Click(object s, RoutedEventArgs e) => Rotate(90);
    private void Rot180_Click(object s, RoutedEventArgs e) => Rotate(180);
    private void ResetCrop_Click(object s, RoutedEventArgs e) =>
        Run(() => _core.Do("pages.crop", new { id = CurrentPage.Id, crop = (CropRect?)null }), reload: true);

    private static string? PickFile(string? filter = null)
    {
        var dlg = new OpenFileDialog { Filter = filter ?? L.T("문서|*.pdf;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.bmp;*.gif;*.webp") };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    private void Insert_Click(object s, RoutedEventArgs e)
    {
        if (PickFile() is not { } path) return;
        var p = CurrentPage;
        Run(() => _core.Call<List<long>>("pages.insert_file", new { id = p.DocId, index = (int)p.Ord + 1, path }), reload: true);
    }

    private void Replace_Click(object s, RoutedEventArgs e)
    {
        if (PickFile() is not { } path) return;
        Run(() => _core.Do("pages.replace_file", new { page = CurrentPage.Id, path, src_index = 0 }), reload: true);
    }

    private void DeletePages_Click(object s, RoutedEventArgs e)
    {
        var pages = SelectedPages();
        if (MessageBox.Show(this, L.F("{0}개 페이지를 삭제할까요? (실행취소 가능)", pages.Count), "FastDesk", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        Run(() => _core.Do("pages.delete", new { ids = pages.Select(p => p.Id).ToArray() }), reload: true);
    }

    private void Extract_Click(object s, RoutedEventArgs e)
    {
        bool cut = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        Run(() => _core.Call<long>("pages.extract", new { page_ids = SelectedPages().Select(p => p.Id).ToArray(), remove = cut }), reload: true);
        EventHub.Raise(new CoreEvent { Type = "changed", What = "desk" });
    }

    private void SplitHere_Click(object s, RoutedEventArgs e)
    {
        var p = CurrentPage;
        if (p.Ord == 0) { MessageBox.Show(this, L.T("첫 페이지에서는 분할할 수 없습니다.")); return; }
        Run(() => _core.Call<List<long>>("docs.split", new { id = p.DocId, at = new[] { p.Ord } }), reload: true);
        EventHub.Raise(new CoreEvent { Type = "changed", What = "desk" });
    }

    private void Numbering_Click(object s, RoutedEventArgs e)
    {
        var (ok, n) = Dialogs.PageNumbering(this, _doc?.PageNumbering);
        if (ok) Run(() => _core.Do("docs.numbering", new { id = _docId, numbering = n }), reload: true);
    }

    private async void Ocr_Click(object s, RoutedEventArgs e)
    {
        try
        {
            if (_core.Status().Ocr)
            {
                int n = _core.Call<int>("ocr.document", new { id = _docId, force = false });
                Hint.Text = L.F("OCR 대기열: {0}페이지 (Tesseract)", n);
            }
            else
            {
                Hint.Text = L.T("Windows OCR 처리 중…");
                int n = await WindowsOcr.RecognizeAsync(_core, _pages);
                Hint.Text = L.F("Windows OCR 완료: {0}페이지", n);
            }
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "OCR"); }
    }

    private void Undo_Click(object s, RoutedEventArgs e) => Run(() => _core.Undo(), reload: true);
    private void Redo_Click(object s, RoutedEventArgs e) => Run(() => _core.Redo(), reload: true);

    private async void ExportPdf_Click(object s, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "PDF|*.pdf", FileName = DeskFileName(_doc?.Name ?? "document") + ".pdf" };
        if (dlg.ShowDialog() != true) return;
        var editable = MessageBox.Show(this, L.T("주석을 편집 가능한 PDF 주석으로 유지할까요?\n(아니요 = 페이지에 병합/플래튼)"), L.T("PDF 내보내기"), MessageBoxButton.YesNo) == MessageBoxResult.Yes;
        try
        {
            await _core.DoAsync("export.pdf", new { ids = new[] { _docId }, path = dlg.FileName, mode = editable ? "editable" : "flatten" });
            Hint.Text = L.T("내보내기 완료: ") + dlg.FileName;
        }
        catch (CoreException ex) { MessageBox.Show(this, ex.Message); }
    }

    public static string DeskFileName(string s) => string.Concat(s.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    // ------------------------------------------------------------------ tools

    private void SetTool(Tool t)
    {
        bool changed = Canvas.Tool != t;
        if (t != Tool.Region) Canvas.ClearRegion();
        Canvas.Tool = t;
        if (changed || PropsBar.Children.Count == 0) BuildPropsBar();
        foreach (var tb in ToolBar.Children.OfType<ToggleButton>()) tb.IsChecked = (string)tb.Tag == t.ToString();
        UpdateStampHighlight();
        Hint.Text = t switch
        {
            Tool.Select => L.T("클릭: 선택 · 드래그: 이동 · 더블클릭: 편집 · Del: 삭제 · 우클릭: 메뉴"),
            Tool.Highlight => L.T("드래그: 자유선 · Shift+드래그: 직선"),
            Tool.Crop => L.T("드래그로 남길 영역 지정"),
            Tool.Mask => L.T("드래그: 흰색으로 가리기 (원본은 보존됨)"),
            Tool.Region => L.T("드래그로 영역 선택 → Ctrl+C 복사 → 다른 문서(또는 다른 프로그램)에서 Ctrl+V"),
            _ => "",
        };
    }

    private void Tool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && Enum.TryParse<Tool>((string)tb.Tag, out var t)) SetTool(t);
    }

    // ------------------------------------------------------------------ tool options

    /// <summary>Right-click on a tool: its full option sheet (Select / Crop get a short menu).</summary>
    private void ShowToolOptions(Tool t, FrameworkElement anchor)
    {
        SetTool(t);
        if (t is Tool.Select or Tool.Crop)
        {
            var m = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Top };
            void Item(string h, Action a, bool enabled = true)
            {
                var mi = new MenuItem { Header = L.T(h), IsEnabled = enabled };
                mi.Click += (_, _) => a();
                m.Items.Add(mi);
            }
            if (t == Tool.Select)
            {
                Item("선택한 주석 속성…", () => { if (Canvas.Selected is { } a) Canvas.EditProperties(a); }, Canvas.Selected is not null);
                Item("붙여넣기", () => Canvas.Paste(null));
                Item("모든 도구 옵션 초기화", () =>
                {
                    Canvas.Styles = Enum.GetValues<Tool>().ToDictionary(x => x, ToolStyle.DefaultFor);
                    BuildPropsBar();
                });
            }
            else Item("크롭 해제", () => ResetCrop_Click(this, new RoutedEventArgs()));
            m.IsOpen = true;
            return;
        }
        var sheet = ToolOptions.Build(t, Canvas.Styles[t], () => { BuildPropsBar(); Canvas.InvalidateVisual(); }, PickStampImage);
        ToolOptions.Show(anchor, sheet, PlacementMode.Top, () => ToolStyle.Save(_core, Canvas.Styles));
    }

    /// <summary>
    /// The strip under the tools: colour swatches (shown as colour only), a palette button with
    /// many more colours, opacity, width, text size and stamp kind — whatever the tool uses.
    /// With the Select tool, a colour click recolours the selected annotation.
    /// </summary>
    private void BuildPropsBar()
    {
        PropsBar.Children.Clear();
        var t = Canvas.Tool;
        var st = Canvas.Styles[t];
        void Changed() { Canvas.InvalidateVisual(); }
        TextBlock Label(string text)
        {
            var l = new TextBlock { Text = L.T(text), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 4, 0), FontSize = 12 };
            l.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            return l;
        }
        bool colours = t is not (Tool.Crop or Tool.ImageStamp or Tool.Region);
        if (colours)
        {
            string current = t == Tool.Select ? "" : st.Color;
            foreach (var hex in t == Tool.Sticky ? new[] { "#fff176", "#ffcc80", "#f8bbd0", "#e1bee7", "#b3e5fc", "#b2dfdb", "#c5e1a5", "#ffffff" }
                     : t == Tool.Mask ? new[] { "#ffffff", "#000000", "#efefef", "#666666" }
                     : ColorSwatch.Quick)
            {
                var dot = new System.Windows.Shapes.Ellipse { Width = 16, Height = 16, Fill = ColorSwatch.BrushOf(hex), StrokeThickness = hex == current ? 2.5 : 1 };
                dot.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, hex == current ? "Accent" : "Hairline");
                var b = new Button { Style = (Style)FindResource("ToolButton"), Padding = new Thickness(3), Content = dot, ToolTip = hex };
                b.Click += (_, _) => PickColour(hex);
                PropsBar.Children.Add(b);
            }
            var more = new ColorSwatch(t == Tool.Select ? null : st.Color) { ToolTip = L.T("더 많은 색… (색 편집 포함)") };
            more.ColorChanged += v => { if (v is not null) PickColour(v); };
            PropsBar.Children.Add(more);
            // 스포이드 (like Paint): the next click on the page takes its colour
            var dropper = new Button { Style = (Style)FindResource("ToolButton"), Padding = new Thickness(5), ToolTip = L.T("스포이드 — 페이지를 누르면 그 자리의 색을 씁니다"),
                Content = new TextBlock { Text = "\uEF3C", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14 } };
            dropper.Click += (_, _) =>
            {
                Canvas.Eyedropper = hex => { PickColour(hex); Hint.Text = L.F("스포이드: {0}", hex); };
                Canvas.Cursor = Cursors.Cross;
                Hint.Text = L.T("페이지에서 가져올 색을 누르세요 (Esc: 취소)");
            };
            PropsBar.Children.Add(dropper);
        }
        if (t is Tool.Sticky or Tool.Highlight or Tool.Text or Tool.Rect or Tool.Ellipse or Tool.Line or Tool.Arrow or Tool.Stamp)
        {
            PropsBar.Children.Add(Label("투명도"));
            var op = new Slider { Width = 70, Minimum = 0.05, Maximum = 1, Value = st.Opacity, VerticalAlignment = VerticalAlignment.Center, ToolTip = L.T("투명도") };
            op.ValueChanged += (_, e) => { st.Opacity = e.NewValue; Changed(); };
            PropsBar.Children.Add(op);
        }
        if (t is Tool.Highlight or Tool.Rect or Tool.Ellipse or Tool.Line or Tool.Arrow)
        {
            PropsBar.Children.Add(Label("굵기"));
            var w = new Slider { Width = 80, Minimum = t == Tool.Highlight ? 2 : 0.5, Maximum = t == Tool.Highlight ? 40 : 20, Value = st.Width, VerticalAlignment = VerticalAlignment.Center };
            w.ValueChanged += (_, e) => { st.Width = e.NewValue; Changed(); };
            PropsBar.Children.Add(w);
        }
        if (t is Tool.Text or Tool.Sticky)
        {
            PropsBar.Children.Add(Label("글자"));
            var size = new ComboBox { Width = 58, IsEditable = true, Text = st.FontSize.ToString("0.#") };
            foreach (var v in new[] { 8, 9, 10, 12, 14, 18, 24, 36 }) size.Items.Add(v.ToString());
            void Apply() { if (double.TryParse(size.Text, out var v)) st.FontSize = Math.Clamp(v, 4, 144); }
            size.SelectionChanged += (_, _) => { if (size.SelectedItem is string sv) { size.Text = sv; Apply(); } };
            size.LostFocus += (_, _) => Apply();
            PropsBar.Children.Add(size);
        }
        if (t == Tool.Stamp)
        {
            var kind = new ComboBox { Width = 130, Margin = new Thickness(10, 0, 0, 0) };
            foreach (var (tag, label) in ToolOptions.StampStyles) kind.Items.Add(new ComboBoxItem { Tag = tag, Content = L.T(label), IsSelected = tag == st.StampStyle });
            kind.SelectionChanged += (_, _) => { if (kind.SelectedItem is ComboBoxItem { Tag: string tag }) st.StampStyle = tag; };
            PropsBar.Children.Add(kind);
        }
        if (t == Tool.ImageStamp)
        {
            var paste = new Button { Style = (Style)FindResource("ToolButton"), Content = L.T("그림 붙여넣기 (Ctrl+V)"), ToolTip = L.T("복사한 그림을 도장으로 등록") };
            paste.Click += (_, _) => PasteStamp();
            PropsBar.Children.Add(paste);
            var pick = new Button { Style = (Style)FindResource("ToolButton"), Content = L.T("파일에서…"), ToolTip = L.T("그림 파일을 도장으로 등록") };
            pick.Click += (_, _) => PickStampImage();
            PropsBar.Children.Add(pick);
        }
        if (t == Tool.Select)
        {
            var props = new Button { Style = (Style)FindResource("ToolButton"), Content = L.T("선택한 주석 속성…"), Margin = new Thickness(8, 0, 0, 0) };
            props.Click += (_, _) => { if (Canvas.Selected is { } a) Canvas.EditProperties(a); };
            PropsBar.Children.Add(props);
        }
        if (ToolOptions.HasOptions(t))
        {
            var opt = new Button
            {
                Style = (Style)FindResource("ToolButton"),
                Margin = new Thickness(6, 0, 0, 0),
                ToolTip = L.T("옵션…"),
                Content = new TextBlock { Text = "\uE712", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14 },
            };
            opt.Click += (_, _) => ShowToolOptions(t, opt);
            PropsBar.Children.Add(opt);
        }
    }

    private void PickColour(string hex)
    {
        var t = Canvas.Tool;
        if (t == Tool.Select)
        {
            // recolour the selected annotation (one undo step)
            if (Canvas.Selected is not { } a) return;
            var st = ToolStyle.FromAnnotation(a);
            st.Color = hex;
            Run(() => _core.UpdateAnnotation(a.Id, st.ApplyTo(a)), reload: false);
            ReloadCurrent();
            return;
        }
        Canvas.Styles[t].Color = hex;
        BuildPropsBar();
        ToolStyle.Save(_core, Canvas.Styles);
    }

    // ------------------------------------------------------------------ page context menu

    private void ShowPageMenu()
    {
        var m = new ContextMenu();
        MenuItem Item(ItemsControl parent, string h, Action a, string? gesture = null, bool enabled = true)
        {
            var mi = new MenuItem { Header = L.T(h), InputGestureText = gesture ?? "", IsEnabled = enabled };
            mi.Click += (_, _) => a();
            parent.Items.Add(mi);
            return mi;
        }
        MenuItem Sub(string h)
        {
            var mi = new MenuItem { Header = L.T(h) };
            m.Items.Add(mi);
            return mi;
        }
        void Sep() => m.Items.Add(new Separator());
        var e = new RoutedEventArgs();

        Item(m, "붙여넣기", () => Canvas.Paste(null), "Ctrl+V");
        Sep();
        var nav = Sub("이동");
        Item(nav, "이전 페이지", () => GoTo(_current - 1), "PageUp", _current > 0);
        Item(nav, "다음 페이지", () => GoTo(_current + 1), "PageDown", _current < _pages.Count - 1);
        Item(nav, "첫 페이지", () => GoTo(0), "Ctrl+Home");
        Item(nav, "마지막 페이지", () => GoTo(_pages.Count - 1), "Ctrl+End");
        var zoom = Sub("보기");
        Item(zoom, "확대", () => ZoomIn_Click(this, e));
        Item(zoom, "축소", () => ZoomOut_Click(this, e));
        Item(zoom, "쪽 맞춤", () => FitPage_Click(this, e));
        Item(zoom, "폭 맞춤", () => FitWidth_Click(this, e));
        Item(zoom, "100%", () => Canvas.SetZoom(1));
        var tools = Sub("주석 도구");
        foreach (var t in Enum.GetValues<Tool>())
        {
            var mi = Item(tools, ToolOptions.ToolName(t), () => SetTool(t));
            mi.IsCheckable = true;
            mi.IsChecked = Canvas.Tool == t;
        }
        Sep();
        var rot = Sub("회전");
        Item(rot, "왼쪽으로 90°", () => RotL_Click(this, e));
        Item(rot, "오른쪽으로 90°", () => RotR_Click(this, e));
        Item(rot, "180°", () => Rot180_Click(this, e));
        Item(m, "영역 크롭", () => SetTool(Tool.Crop));
        Item(m, "크롭 해제", () => ResetCrop_Click(this, e), enabled: CurrentPage.Crop is not null);
        Sep();
        var pages = Sub("페이지");
        Item(pages, "현재 페이지 뒤에 파일 삽입", () => Insert_Click(this, e));
        Item(pages, "페이지 교체", () => Replace_Click(this, e));
        Item(pages, "선택 페이지를 새 문서로 추출", () => Extract_Click(this, e));
        Item(pages, "현재 페이지부터 분할", () => SplitHere_Click(this, e), enabled: _current > 0);
        Item(pages, "선택 페이지 삭제", () => DeletePages_Click(this, e));
        Item(m, "페이지 번호", () => Numbering_Click(this, e));
        Item(m, "텍스트 인식 (OCR)", () => Ocr_Click(this, e));
        var calc = Sub("도면 산출 (aiwa)");
        calc.Icon = MainWindow.MenuIcon("\uE8EF");
        Item(calc, "이 페이지 앙카 산출…", () => CountPage("anchor"));
        Item(calc, "이 페이지 스리브 산출…", () => CountPage("sleeve"));
        Item(m, "페이지 텍스트 복사", CopyPageText);
        Item(m, "페이지를 이미지로 저장…", SavePageImage);
        Sep();
        Item(m, "실행취소", () => Undo_Click(this, e), "Ctrl+Z");
        Item(m, "다시실행", () => Redo_Click(this, e), "Ctrl+Y");
        Sep();
        Item(m, "인쇄…", PrintPages, "Ctrl+P");
        Item(m, "PDF 내보내기", () => ExportPdf_Click(this, e));
        m.IsOpen = true;
    }

    // ------------------------------------------------------------------ 앙카 / 스리브 산출 of this page

    private void AnchorPage_Click(object s, RoutedEventArgs e) => CountPage("anchor");
    private void SleevePage_Click(object s, RoutedEventArgs e) => CountPage("sleeve");

    private void CountPage(string mode)
    {
        if (Owner is not MainWindow main) return;
        try { main.OpenCount(_core.Document(_docId), mode, _current + 1); }
        catch (CoreException ex) { MessageBox.Show(this, ex.Message, "FastDesk"); }
    }

    private void CopyPageText()
    {
        try
        {
            var r = _core.CallRaw("pages.text", new { id = CurrentPage.Id }) as System.Text.Json.Nodes.JsonArray;
            var text = r is { Count: > 0 } ? r[0]?.GetValue<string>() : null;
            if (string.IsNullOrWhiteSpace(text)) { Hint.Text = L.T("이 페이지에는 인식된 텍스트가 없습니다. 먼저 OCR을 실행하세요."); return; }
            Clipboard.SetText(text);
            Hint.Text = L.T("페이지 텍스트를 복사했습니다.");
        }
        catch (Exception ex) { Hint.Text = ex.Message; }
    }

    private async void SavePageImage()
    {
        var dlg = new SaveFileDialog { Filter = "PNG|*.png", FileName = $"{DeskFileName(_doc?.Name ?? "page")}_{_current + 1:000}.png" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            await _core.DoAsync("render.page_png", new { page = CurrentPage.Id, dpi = 200.0, path = dlg.FileName, annotated = true });
            Hint.Text = L.T("이미지 저장: ") + dlg.FileName;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "FastDesk"); }
    }

    private void PickStampImage()
    {
        if (PickFile(L.T("이미지|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp")) is not { } path) return;
        if (StampLibrary.FromFile(path) is { } img) NewStamp(img, System.IO.Path.GetFileNameWithoutExtension(path));
        else MessageBox.Show(this, L.T("그림을 읽을 수 없습니다."), "FastDesk");
    }
}
