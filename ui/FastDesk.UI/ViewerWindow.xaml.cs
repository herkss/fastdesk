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

    public ViewerWindow(long docId, int startPage, TileImages tiles)
    {
        InitializeComponent();
        L.Apply(this);
        _tiles = tiles;
        _docId = docId;
        _current = startPage;
        Canvas.Attach(_core, tiles);
        Canvas.AnnotationsChanged += () => ReloadCurrent();
        Canvas.CropRequested += r => Run(() => _core.Do("pages.crop", new { id = CurrentPage.Id, crop = r }), reload: true);
        Canvas.ZoomChanged += z => ZoomLabel.Text = $"{z * 100:0}%";
        EventHub.Received += OnCoreEvent;
        Closed += (_, _) => EventHub.Received -= OnCoreEvent;
        PreviewKeyDown += OnKey;
        SourceInitialized += (_, _) => WindowStyling.Apply(this);
        Loaded += (_, _) => Reload(refit: true);
    }

    private Page CurrentPage => _pages[Math.Clamp(_current, 0, _pages.Count - 1)];

    private void OnCoreEvent(CoreEvent e)
    {
        switch (e.Type)
        {
            case "tile_ready" when e.Blob is not null:
                _tiles.OnTileReady(e.Blob, e.Page ?? 0);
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
        if (reload) Reload(refit: false);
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
        Title = $"{_doc.Name} — FastDesk";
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
        switch (e.Key)
        {
            case Key.PageDown: GoTo(_current + 1); e.Handled = true; break;
            case Key.PageUp: GoTo(_current - 1); e.Handled = true; break;
            case Key.Home when ctrl: GoTo(0); e.Handled = true; break;
            case Key.End when ctrl: GoTo(_pages.Count - 1); e.Handled = true; break;
            case Key.Z when ctrl: Undo_Click(this, e); e.Handled = true; break;
            case Key.Y when ctrl: Redo_Click(this, e); e.Handled = true; break;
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
        Canvas.Tool = t;
        foreach (var tb in ToolBar.Children.OfType<ToggleButton>()) tb.IsChecked = (string)tb.Tag == t.ToString();
        Hint.Text = t switch
        {
            Tool.Select => L.T("클릭: 선택 · 드래그: 이동 · 더블클릭: 편집 · Del: 삭제 · 우클릭: 메뉴"),
            Tool.Highlight => L.T("드래그: 자유선 · Shift+드래그: 직선"),
            Tool.Crop => L.T("드래그로 남길 영역 지정"),
            Tool.Mask => L.T("드래그: 흰색으로 가리기 (원본은 보존됨)"),
            _ => "",
        };
    }

    private void Tool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && Enum.TryParse<Tool>((string)tb.Tag, out var t)) SetTool(t);
    }

    private void StampStyle_Changed(object s, SelectionChangedEventArgs e)
    {
        if (StampStyle.SelectedItem is ComboBoxItem ci && Canvas is not null) Canvas.StampStyle = (string)ci.Tag;
    }

    private void Color_Changed(object s, SelectionChangedEventArgs e)
    {
        if (ColorBox.SelectedItem is ComboBoxItem ci && Canvas is not null) Canvas.ToolColor = Paint.Color((string)ci.Tag, SKColors.Red);
    }

    private void Width_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Canvas is not null) Canvas.ToolWidth = (float)e.NewValue;
    }

    private void TextSize_Changed(object s, RoutedEventArgs e)
    {
        var txt = (TextSizeBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? TextSizeBox.Text;
        if (Canvas is not null && float.TryParse(txt, out var v)) Canvas.TextSize = Math.Clamp(v, 4, 144);
    }

    private void PickStampImage_Click(object s, RoutedEventArgs e)
    {
        if (PickFile(L.T("이미지|*.png;*.jpg;*.jpeg;*.bmp;*.gif")) is not { } path) return;
        try
        {
            var r = _core.CallRaw("blobs.put_image", new { path })!;
            Canvas.StampImageBlob = r["blob"]!.GetValue<string>();
            Canvas.StampImageAspect = (float)(r["width"]!.GetValue<double>() / Math.Max(1, r["height"]!.GetValue<double>()));
            SetTool(Tool.ImageStamp);
        }
        catch (CoreException ex) { MessageBox.Show(this, ex.Message); }
    }
}
