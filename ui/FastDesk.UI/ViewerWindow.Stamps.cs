using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FastDesk.Core;
using FastDesk.UI.Controls;
using FastDesk.UI.Services;

namespace FastDesk.UI;

/// <summary>
/// 도장 bar: every stamp as a preview icon under the top bar — the built-in ones (승인, 반려,
/// 접수, 대외비, 날짜, 문구) and the pictures registered as stamps (pasted with Ctrl+V or added
/// from a file). Clicking an icon arms the stamp tool with it; the next click on the page stamps.
/// </summary>
public partial class ViewerWindow
{
    private List<StampEntry> _stamps = new();
    private readonly HashSet<string> _stampPending = new();
    private readonly Dictionary<string, Border> _stampTiles = new();

    /// <summary>Largest side of a registered picture, in pixels (one tile at the canvas' stamp level).</summary>
    private const int StampMaxPx = 360;

    private void InitStampBar()
    {
        Button Action(string glyph, string text, string tip, Action click)
        {
            var b = new Button
            {
                Style = (Style)FindResource("ToolButton"),
                ToolTip = L.T(tip),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = L.T(text), Margin = new Thickness(6, 0, 0, 0), FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    },
                },
            };
            b.Click += (_, _) => click();
            return b;
        }
        StampActions.Children.Add(Action("", "붙여넣기", "복사한 그림을 도장으로 등록 (Ctrl+V)", PasteStamp));
        StampActions.Children.Add(Action("", "추가…", "그림 파일을 도장으로 등록", PickStampImage));
        StampBarHost.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetData(DataFormats.FileDrop) is string[] f && f.Any(StampLibrary.IsImageFile) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        StampBarHost.Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
            foreach (var f in files.Where(StampLibrary.IsImageFile))
                if (StampLibrary.FromFile(f) is { } img) NewStamp(img, System.IO.Path.GetFileNameWithoutExtension(f));
        };
        BuildStampBar();
    }

    private void BuildStampBar()
    {
        _stamps = StampLibrary.Load(_core);
        StampStrip.Children.Clear();
        _stampTiles.Clear();
        var st = Canvas.Styles[Tool.Stamp];
        foreach (var (tag, label) in ToolOptions.StampStyles)
        {
            string text = tag switch
            {
                "date" => DateTime.Now.ToString("yyyy-MM-dd"),
                "custom" => st.StampText.Length > 0 ? st.StampText : L.T("문구"),
                "confidential" => L.T("대외비"),
                _ => Paint.StampLabel(tag, null),
            };
            var tile = Tile("b:" + tag, BuiltInPreview(text, st.Color), L.T(label));
            var t = tag;
            tile.MouseLeftButtonUp += (_, _) =>
            {
                Canvas.Styles[Tool.Stamp].StampStyle = t;
                SetTool(Tool.Stamp);
                BuildPropsBar();
                UpdateStampHighlight();
            };
            StampStrip.Children.Add(tile);
        }
        if (_stamps.Count > 0)
        {
            var sep = new Border { Width = 1, Height = 30, Margin = new Thickness(6, 0, 6, 0) };
            sep.SetResourceReference(Border.BackgroundProperty, "Hairline");
            StampStrip.Children.Add(sep);
        }
        foreach (var s in _stamps)
        {
            FrameworkElement preview;
            if (BlobImage(s.Blob) is { } img)
                preview = new Image { Source = img, Height = 32, MaxWidth = 90, Stretch = Stretch.Uniform };
            else
            {
                _stampPending.Add(s.Blob);
                preview = new TextBlock { Text = "…", Width = 40, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            }
            var tile = Tile("i:" + s.Id, preview, s.Name + "\n" + L.T("우클릭: 이름 바꾸기 · 삭제"));
            var entry = s;
            tile.MouseLeftButtonUp += (_, _) => UseStamp(entry);
            tile.MouseRightButtonUp += (_, e) => { e.Handled = true; StampMenu(entry, tile); };
            StampStrip.Children.Add(tile);
        }
        if (_stamps.Count == 0)
        {
            var hint = new TextBlock { Text = L.T("그림(도장 · 서명)을 복사한 뒤 Ctrl+V를 누르면 여기에 도장으로 등록됩니다"), FontSize = 11.5, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            StampStrip.Children.Add(hint);
        }
        UpdateStampHighlight();
    }

    private Border Tile(string key, FrameworkElement content, string tip)
    {
        var b = new Border
        {
            Child = content,
            Padding = new Thickness(5, 3, 5, 3),
            Margin = new Thickness(2, 0, 2, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1.5),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = tip,
            VerticalAlignment = VerticalAlignment.Center,
        };
        b.MouseEnter += (_, _) => { if (!IsSelectedTile(key)) b.SetResourceReference(Border.BackgroundProperty, "HoverFill"); };
        b.MouseLeave += (_, _) => { if (!IsSelectedTile(key)) b.Background = Brushes.Transparent; };
        _stampTiles[key] = b;
        return b;
    }

    private static FrameworkElement BuiltInPreview(string text, string? colour)
    {
        var brush = ColorSwatch.BrushOf(string.IsNullOrEmpty(colour) ? "#d32f2f" : colour);
        var label = new TextBlock { Text = text, Foreground = brush, FontWeight = FontWeights.Bold, Margin = new Thickness(3, 0, 3, 0) };
        return new Border
        {
            Width = 74,
            Height = 30,
            Background = Brushes.White,
            BorderBrush = brush,
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(1.5),
            Child = new Border { BorderBrush = brush, BorderThickness = new Thickness(0.8), Child = new Viewbox { Child = label, Stretch = Stretch.Uniform } },
        };
    }

    private string? SelectedStampKey => Canvas.Tool switch
    {
        Tool.Stamp => "b:" + Canvas.Styles[Tool.Stamp].StampStyle,
        Tool.ImageStamp => _stamps.FirstOrDefault(s => s.Blob == Canvas.StampImageBlob) is { } s ? "i:" + s.Id : null,
        _ => null,
    };

    private bool IsSelectedTile(string key) => SelectedStampKey == key;

    private void UpdateStampHighlight()
    {
        var sel = SelectedStampKey;
        foreach (var (key, b) in _stampTiles)
        {
            if (key == sel)
            {
                b.SetResourceReference(Border.BorderBrushProperty, "Accent");
                b.SetResourceReference(Border.BackgroundProperty, "AccentSoft");
            }
            else
            {
                b.BorderBrush = Brushes.Transparent;
                b.Background = Brushes.Transparent;
            }
        }
    }

    private void UseStamp(StampEntry s)
    {
        Canvas.StampImageBlob = s.Blob;
        Canvas.StampImageAspect = (float)(s.W / Math.Max(1, s.H));
        SetTool(Tool.ImageStamp);
        Hint.Text = L.F("{0}: 페이지를 클릭하면 찍힙니다", s.Name);
        UpdateStampHighlight();
    }

    private void StampMenu(StampEntry s, FrameworkElement anchor)
    {
        var m = new ContextMenu { PlacementTarget = anchor };
        var rename = new MenuItem { Header = L.T("이름 바꾸기…"), Icon = MainWindow.MenuIcon("") };
        rename.Click += (_, _) =>
        {
            if (Dialogs.Prompt(this, L.T("도장"), L.T("도장 이름:"), s.Name) is not { Length: > 0 } name) return;
            var list = StampLibrary.Load(_core);
            int i = list.FindIndex(x => x.Id == s.Id);
            if (i < 0) return;
            list[i] = list[i] with { Name = name.Trim() };
            StampLibrary.Save(_core, list);
            BuildStampBar();
        };
        var remove = new MenuItem { Header = L.T("도장 목록에서 삭제"), Icon = MainWindow.MenuIcon("") };
        remove.Click += (_, _) =>
        {
            // pages already stamped keep their picture; only the library entry goes
            var list = StampLibrary.Load(_core);
            list.RemoveAll(x => x.Id == s.Id);
            StampLibrary.Save(_core, list);
            if (Canvas.StampImageBlob == s.Blob) { Canvas.StampImageBlob = null; SetTool(Tool.Select); }
            BuildStampBar();
        };
        m.Items.Add(rename);
        m.Items.Add(remove);
        m.IsOpen = true;
    }

    private void PasteStamp()
    {
        if (StampLibrary.ClipboardImage() is { } img) NewStamp(img, null);
        else MessageBox.Show(this, L.T("클립보드에 그림이 없습니다.\n도장이나 서명 그림을 복사(Ctrl+C)한 뒤 다시 눌러 주세요."), "FastDesk");
    }

    /// <summary>Register a picture as a stamp (asks for a name and a transparent background) and arm it.</summary>
    private void NewStamp(BitmapSource picture, string? name)
    {
        var suggested = name ?? L.F("도장 {0}", StampLibrary.Load(_core).Count + 1);
        if (StampLibrary.AskNew(this, picture, suggested) is not { } answer) return;
        try
        {
            var img = Downscale(StampLibrary.Prepare(picture, answer.ClearWhite), StampMaxPx);
            var entry = StampLibrary.Add(_core, img, answer.Name);
            BuildStampBar();
            UseStamp(entry);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "FastDesk"); }
    }

    private static BitmapSource Downscale(BitmapSource src, int maxPx)
    {
        int longest = Math.Max(src.PixelWidth, src.PixelHeight);
        if (longest <= maxPx) return src;
        double s = (double)maxPx / longest;
        var t = new TransformedBitmap(src, new ScaleTransform(s, s));
        t.Freeze();
        return t;
    }

    /// <summary>The stamp picture as a small bitmap (from the tile cache; null until it is rendered).</summary>
    private BitmapSource? BlobImage(string blob)
    {
        if (!_core.TryGetTile(blob, 0, 1, 0, 0, out var rgba, out int w, out int h) || rgba is null) return null;
        for (int i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]); // RGBA → BGRA
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, rgba, w * 4);
        bmp.Freeze();
        return bmp;
    }
}
