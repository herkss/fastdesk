using System.Windows;
using System.Windows.Input;
using FastDesk.Core;
using FastDesk.UI.Services;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;

namespace FastDesk.UI.Controls;

public enum Tool { Select, Sticky, Highlight, Text, Rect, Ellipse, Line, Arrow, Stamp, ImageStamp, Mask, Crop }

/// <summary>
/// One page with its overlay layer. The base raster is drawn from the tile pyramid (the 1/8
/// thumbnail first, then sharper tiles as they arrive); annotations are vector overlays that
/// never touch the source.
/// </summary>
public sealed class PageCanvas : SKElement
{
    private FastDeskCore? _core;
    private TileImages? _tiles;
    private Page? _page;
    private List<Annotation> _anns = new();
    private PageNumbering? _numbering;
    private long _pageIndex, _pageTotal;

    private float _zoom = 1;
    private SKPoint _pan;
    private bool _fitPending = true;

    public Tool Tool { get; set; } = Tool.Select;
    public SKColor ToolColor { get; set; } = new(0xe5, 0x39, 0x35);
    public float ToolWidth { get; set; } = 2;
    public string StampStyle { get; set; } = "approved";
    public string? StampImageBlob { get; set; }
    public float StampImageAspect { get; set; } = 1;
    public float TextSize { get; set; } = 12;

    public long? SelectedAnnotation { get; private set; }

    public event Action? AnnotationsChanged;
    public event Action<CropRect>? CropRequested;
    public event Action<float>? ZoomChanged;

    private enum Drag { None, Pan, Create, MoveAnn }
    private Drag _drag;
    private Point _downScreen;
    private SKPoint _downSrc, _curSrc;
    private readonly List<double[]> _ink = new();
    private bool _spaceDown;
    private readonly Dictionary<string, SKImage> _stampImages = new();

    public PageCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        // Repaint with the new palette when the theme changes (subscribed only while on screen).
        Action repaint = InvalidateVisual;
        Loaded += (_, _) => Themes.Changed += repaint;
        Unloaded += (_, _) => Themes.Changed -= repaint;
    }

    public void Attach(FastDeskCore core, TileImages tiles)
    {
        _core = core;
        _tiles = tiles;
    }

    public Page? Page => _page;

    public void Show(Page page, List<Annotation> anns, PageNumbering? numbering, long index, long total, bool refit)
    {
        bool sizeChanged = _page is null || _page.DisplaySize != page.DisplaySize;
        _page = page;
        _anns = anns;
        _numbering = numbering;
        _pageIndex = index;
        _pageTotal = total;
        if (SelectedAnnotation is { } s && anns.All(a => a.Id != s)) SelectedAnnotation = null;
        if (refit || sizeChanged) _fitPending = true;
        InvalidateVisual();
    }

    public void FitPage() { _fitPending = true; InvalidateVisual(); }

    public void FitWidth()
    {
        if (_page is null) return;
        var (w, _) = _page.DisplaySize;
        _zoom = (float)((ActualWidth - 40) / w);
        _pan = new SKPoint(20, 20);
        _fitPending = false;
        ZoomChanged?.Invoke(_zoom);
        InvalidateVisual();
    }

    public void SetZoom(float z, Point? around = null)
    {
        var c = around ?? new Point(ActualWidth / 2, ActualHeight / 2);
        float nz = Math.Clamp(z, 0.05f, 16f);
        _pan = new SKPoint((float)(c.X - (c.X - _pan.X) * nz / _zoom), (float)(c.Y - (c.Y - _pan.Y) * nz / _zoom));
        _zoom = nz;
        ZoomChanged?.Invoke(_zoom);
        InvalidateVisual();
    }

    public float Zoom => _zoom;

    /// <summary>Screen (DIP) ← page source space.</summary>
    private SKMatrix ViewMatrix()
    {
        var (m, _, _) = Paint.PageMatrix(_page!, _zoom);
        return m.PostConcat(SKMatrix.CreateTranslation(_pan.X, _pan.Y));
    }

    private SKPoint ToSource(Point p)
    {
        if (_page is null) return SKPoint.Empty;
        ViewMatrix().TryInvert(out var inv);
        return inv.MapPoint((float)p.X, (float)p.Y);
    }

    // ------------------------------------------------------------------ painting

    protected override void OnPaintSurface(SKPaintSurfaceEventArgs e)
    {
        var c = e.Surface.Canvas;
        c.Clear(Themes.Current.Sk(Themes.Current.ViewerBg));
        if (_page is null || _tiles is null) return;
        float dpi = ActualWidth > 0 ? e.Info.Width / (float)ActualWidth : 1;
        if (_fitPending && ActualWidth > 10)
        {
            var (w, h) = _page.DisplaySize;
            _zoom = (float)Math.Min((ActualWidth - 40) / w, (ActualHeight - 40) / h);
            _pan = new SKPoint((float)(ActualWidth - w * _zoom) / 2, (float)(ActualHeight - h * _zoom) / 2);
            _fitPending = false;
            ZoomChanged?.Invoke(_zoom);
        }
        c.Scale(dpi);
        var (pm, dw, dh) = Paint.PageMatrix(_page, _zoom);
        var vm = pm.PostConcat(SKMatrix.CreateTranslation(_pan.X, _pan.Y));

        // page shadow + paper in final display space
        using (var sh = new SKPaint { Color = new SKColor(0, 0, 0, 38), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 14), IsAntialias = true })
            c.DrawRect(SKRect.Create(_pan.X, _pan.Y + 6, dw, dh), sh);
        using (var paper = new SKPaint { Color = SKColors.White })
            c.DrawRect(SKRect.Create(_pan.X, _pan.Y, dw, dh), paper);

        c.Save();
        c.ClipRect(SKRect.Create(_pan.X, _pan.Y, dw, dh));
        c.Concat(vm);
        var srcRect = SKRect.Create(0, 0, (float)_page.Width, (float)_page.Height);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

        // 1) instant low-res base
        if (_tiles.Get(_page.Blob, _page.SrcIndex, 0) is { } thumb) c.DrawImage(thumb, srcRect, sampling);

        // 2) sharp tiles for the visible part only
        byte level = TileImages.LevelFor(_zoom * dpi);
        if (level > 0)
        {
            vm.TryInvert(out var inv);
            var vis = inv.MapRect(SKRect.Create(0, 0, (float)ActualWidth, (float)ActualHeight));
            vis.Intersect(srcRect);
            double s = TileImages.LevelScale(level);
            var (_, _, cols, rows) = TileImages.LevelDims(_page.Width, _page.Height, level);
            int tx0 = Math.Max(0, (int)(vis.Left * s / TileImages.Tile)), tx1 = Math.Min(cols - 1, (int)(vis.Right * s / TileImages.Tile));
            int ty0 = Math.Max(0, (int)(vis.Top * s / TileImages.Tile)), ty1 = Math.Min(rows - 1, (int)(vis.Bottom * s / TileImages.Tile));
            for (int ty = ty0; ty <= ty1; ty++)
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    var img = _tiles.Get(_page.Blob, _page.SrcIndex, level, (uint)tx, (uint)ty);
                    if (img is null) continue;
                    var dst = SKRect.Create((float)(tx * TileImages.Tile / s), (float)(ty * TileImages.Tile / s), (float)(img.Width / s), (float)(img.Height / s));
                    c.DrawImage(img, dst, sampling);
                }
        }

        // 3) overlay annotations
        var shown = _drag == Drag.MoveAnn && SelectedAnnotation is { } sid
            ? _anns.Select(a => a.Id == sid ? Moved(a, _curSrc.X - _downSrc.X, _curSrc.Y - _downSrc.Y) : a).ToList()
            : _anns;
        Paint.Annotations(c, shown, StampImage, SelectedAnnotation);
        if (_drag == Drag.Create) DrawPreview(c);
        c.Restore();

        // 4) page number preview (final display space)
        if (_numbering?.Label(_pageIndex, _pageTotal) is { } label)
        {
            c.Save();
            c.Translate(_pan.X, _pan.Y);
            c.Scale(_zoom);
            float W = dw / _zoom, H = dh / _zoom, fs = (float)_numbering.FontSize, mg = (float)_numbering.Margin;
            using var f = new SKFont(Paint.For(label), fs);
            float tw = f.MeasureText(label);
            float x = _numbering.Position switch
            {
                "top_left" or "bottom_left" => mg,
                "top_right" or "bottom_right" => W - mg - tw,
                _ => (W - tw) / 2,
            };
            float y = _numbering.Position.StartsWith("top") ? mg + fs : H - mg;
            using var p = new SKPaint { Color = Paint.Color(_numbering.Color, SKColors.Black), IsAntialias = true };
            c.DrawText(label, x, y, SKTextAlign.Left, f, p);
            c.Restore();
        }
    }

    private SKImage? StampImage(string blob)
    {
        if (_stampImages.TryGetValue(blob, out var i)) return i;
        var img = _tiles?.Get(blob, 0, 2);
        if (img is not null) _stampImages[blob] = img;
        return img;
    }

    private static Annotation Moved(Annotation a, float dx, float dy)
    {
        var m = a.ToPayload();
        m.Id = a.Id;
        if (m.X is not null) m.X += dx;
        if (m.Y is not null) m.Y += dy;
        if (m.X1 is not null) { m.X1 += dx; m.X2 += dx; m.Y1 += dy; m.Y2 += dy; }
        if (m.Points is not null) m.Points = m.Points.Select(p => new[] { p[0] + dx, p[1] + dy }).ToList();
        return m;
    }

    private SKRect DragRect() => new SKRect(_downSrc.X, _downSrc.Y, _curSrc.X, _curSrc.Y).Standardized;

    private void DrawPreview(SKCanvas c)
    {
        var a = BuildAnnotation(preview: true);
        if (a is not null) Paint.Annotation(c, a, StampImage);
        if (Tool == Tool.Crop)
        {
            using var p = new SKPaint { Color = new SKColor(0x19, 0x76, 0xd2), IsStroke = true, StrokeWidth = 1.5f / _zoom, PathEffect = SKPathEffect.CreateDash(new[] { 6f / _zoom, 4f / _zoom }, 0) };
            c.DrawRect(DragRect(), p);
        }
    }

    private string Col => Paint.Hex(ToolColor);

    private Annotation? BuildAnnotation(bool preview)
    {
        var r = DragRect();
        switch (Tool)
        {
            case Tool.Rect:
            case Tool.Ellipse:
                if (!preview && (r.Width < 3 || r.Height < 3)) return null;
                return new Annotation { Kind = Tool == Tool.Rect ? "rect" : "ellipse", X = r.Left, Y = r.Top, W = r.Width, H = r.Height, Stroke = Col, Width = ToolWidth };
            case Tool.Mask:
                if (!preview && (r.Width < 3 || r.Height < 3)) return null;
                return new Annotation { Kind = "mask", X = r.Left, Y = r.Top, W = r.Width, H = r.Height, Color = "#ffffffff" };
            case Tool.Line:
            case Tool.Arrow:
                if (!preview && SKPoint.Distance(_downSrc, _curSrc) < 3) return null;
                return new Annotation { Kind = "line", X1 = _downSrc.X, Y1 = _downSrc.Y, X2 = _curSrc.X, Y2 = _curSrc.Y, Stroke = Col, Width = ToolWidth, ArrowEnd = Tool == Tool.Arrow };
            case Tool.Highlight:
            {
                var pts = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                    ? new List<double[]> { new double[] { _downSrc.X, _downSrc.Y }, new double[] { _curSrc.X, _curSrc.Y } }
                    : _ink.ToList();
                if (pts.Count < 2) return null;
                var hc = ToolColor.WithAlpha(0x80);
                return new Annotation { Kind = "highlight", Points = pts, Color = Paint.Hex(hc), Width = Math.Max(6, ToolWidth * 5) };
            }
            case Tool.Text:
                if (!preview) return null; // created after the text prompt
                return new Annotation { Kind = "rect", X = r.Left, Y = r.Top, W = r.Width, H = r.Height, Stroke = "#1976d2ff", Width = 0.8 };
            default:
                return null;
        }
    }

    // ------------------------------------------------------------------ input

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            SetZoom(_zoom * (e.Delta > 0 ? 1.15f : 1 / 1.15f), e.GetPosition(this));
        else
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) _pan.X += e.Delta * 0.5f; else _pan.Y += e.Delta * 0.5f;
            InvalidateVisual();
        }
        e.Handled = true;
    }

    private Annotation? HitAnnotation(SKPoint src)
    {
        for (int i = _anns.Count - 1; i >= 0; i--)
        {
            var (x, y, w, h) = _anns[i].Bounds();
            if (SKRect.Create((float)x - 3, (float)y - 3, (float)w + 6, (float)h + 6).Contains(src)) return _anns[i];
        }
        return null;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        Focus();
        if (_page is null || _core is null) return;
        _downScreen = e.GetPosition(this);
        _downSrc = _curSrc = ToSource(_downScreen);
        if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && _spaceDown))
        {
            _drag = Drag.Pan;
            CaptureMouse();
            return;
        }
        if (e.ChangedButton == MouseButton.Right)
        {
            var hit = HitAnnotation(_downSrc);
            if (hit is not null) ShowAnnotationMenu(hit);
            return;
        }
        if (e.ChangedButton != MouseButton.Left) return;

        switch (Tool)
        {
            case Tool.Select:
            {
                var hit = HitAnnotation(_downSrc);
                SelectedAnnotation = hit?.Id;
                if (hit is not null && e.ClickCount == 2) { EditText(hit); return; }
                _drag = hit is null ? Drag.Pan : Drag.MoveAnn;
                CaptureMouse();
                InvalidateVisual();
                return;
            }
            case Tool.Sticky:
            {
                var text = Dialogs.Prompt(Window.GetWindow(this), L.T("포스트잇"), L.T("메모 내용:"), "", multiline: true);
                if (text is null) return;
                Commit(new Annotation { Kind = "sticky", X = _downSrc.X, Y = _downSrc.Y, W = 150, H = 100, Text = text, Color = Paint.Hex(ToolColor.WithAlpha(255)), Collapsed = false });
                return;
            }
            case Tool.Stamp:
                Commit(new Annotation
                {
                    Kind = "stamp", X = _downSrc.X - 70, Y = _downSrc.Y - 30, W = 140, H = 60, Style = StampStyle, Color = Col,
                    Text = StampStyle == "custom" ? Dialogs.Prompt(Window.GetWindow(this), L.T("도장"), L.T("도장 문구:"), L.T("확인")) ?? "" : "",
                    Date = StampStyle is "date" or "approved" or "received" ? DateTime.Now.ToString("yyyy-MM-dd") : null,
                });
                return;
            case Tool.ImageStamp:
                if (StampImageBlob is null) { MessageBox.Show(L.T("먼저 도장 이미지를 선택하세요.")); return; }
                Commit(new Annotation { Kind = "stamp", Style = "image", ImageBlob = StampImageBlob, X = _downSrc.X - 50, Y = _downSrc.Y - 50 / StampImageAspect, W = 100, H = 100 / StampImageAspect, Text = "" });
                return;
            default:
                _ink.Clear();
                _ink.Add(new double[] { _downSrc.X, _downSrc.Y });
                _drag = Drag.Create;
                CaptureMouse();
                return;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_drag == Drag.None || _page is null) return;
        var p = e.GetPosition(this);
        if (_drag == Drag.Pan)
        {
            _pan.X += (float)(p.X - _downScreen.X);
            _pan.Y += (float)(p.Y - _downScreen.Y);
            _downScreen = p;
        }
        else
        {
            _curSrc = ToSource(p);
            if (_drag == Drag.Create && Tool == Tool.Highlight) _ink.Add(new double[] { _curSrc.X, _curSrc.Y });
        }
        InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        var drag = _drag;
        _drag = Drag.None;
        ReleaseMouseCapture();
        if (_core is null || _page is null) return;
        if (drag == Drag.MoveAnn && SelectedAnnotation is { } id)
        {
            float dx = _curSrc.X - _downSrc.X, dy = _curSrc.Y - _downSrc.Y;
            if (Math.Abs(dx) + Math.Abs(dy) > 0.5)
            {
                _core.Do("annots.move", new { ids = new[] { id }, dx, dy });
                AnnotationsChanged?.Invoke();
            }
        }
        else if (drag == Drag.Create)
        {
            if (Tool == Tool.Crop)
            {
                var r = DragRect();
                r.Intersect(SKRect.Create(0, 0, (float)_page.Width, (float)_page.Height));
                if (r.Width > 5 && r.Height > 5) CropRequested?.Invoke(new CropRect { X = r.Left, Y = r.Top, W = r.Width, H = r.Height });
            }
            else if (Tool == Tool.Text)
            {
                var r = DragRect();
                if (r.Width < 20) r = SKRect.Create(r.Left, r.Top, 200, Math.Max(r.Height, TextSize * 2));
                var text = Dialogs.Prompt(Window.GetWindow(this), L.T("텍스트 상자"), L.T("텍스트:"), "", multiline: true);
                if (!string.IsNullOrEmpty(text))
                    Commit(new Annotation { Kind = "text", X = r.Left, Y = r.Top, W = r.Width, H = Math.Max(r.Height, TextSize * 1.6f), Text = text, Size = TextSize, Color = Col });
            }
            else if (BuildAnnotation(preview: false) is { } a) Commit(a);
        }
        InvalidateVisual();
    }

    private void Commit(Annotation a)
    {
        if (_core is null || _page is null) return;
        SelectedAnnotation = _core.AddAnnotation(_page.Id, a);
        AnnotationsChanged?.Invoke();
    }

    private void EditText(Annotation a)
    {
        if (_core is null || a.Kind is not ("sticky" or "text" or "stamp")) return;
        var text = Dialogs.Prompt(Window.GetWindow(this), L.T("편집"), L.T("텍스트:"), a.Text ?? "", multiline: a.Kind != "stamp");
        if (text is null) return;
        var u = a.ToPayload();
        u.Text = text;
        _core.UpdateAnnotation(a.Id, u);
        AnnotationsChanged?.Invoke();
    }

    private void ShowAnnotationMenu(Annotation a)
    {
        if (_core is null) return;
        SelectedAnnotation = a.Id;
        InvalidateVisual();
        var menu = new System.Windows.Controls.ContextMenu();
        void Item(string header, Action act)
        {
            var mi = new System.Windows.Controls.MenuItem { Header = header };
            mi.Click += (_, _) => { act(); AnnotationsChanged?.Invoke(); };
            menu.Items.Add(mi);
        }
        if (a.Kind == "sticky")
            Item(a.Collapsed == true ? L.T("펴기 (Expand)") : L.T("접기 (Fold)"), () =>
            {
                var u = a.ToPayload();
                u.Collapsed = !(a.Collapsed ?? false);
                _core.UpdateAnnotation(a.Id, u);
            });
        if (a.Kind is "sticky" or "text" or "stamp") Item(L.T("텍스트 편집"), () => EditText(a));
        Item(L.T("맨 앞으로"), () => _core.Do("annots.restack", new { id = a.Id, front = true }));
        Item(L.T("맨 뒤로"), () => _core.Do("annots.restack", new { id = a.Id, front = false }));
        Item(L.T("색상을 현재 색으로"), () =>
        {
            var u = a.ToPayload();
            if (u.Kind is "rect" or "ellipse" or "line") u.Stroke = Col; else if (u.Kind == "highlight") u.Color = Paint.Hex(ToolColor.WithAlpha(0x80)); else u.Color = Col;
            _core.UpdateAnnotation(a.Id, u);
        });
        Item(L.T("삭제"), () => _core.Do("annots.delete", new { ids = new[] { a.Id } }));
        menu.IsOpen = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Space) _spaceDown = true;
        if (e.Key == Key.Delete && SelectedAnnotation is { } id && _core is not null)
        {
            _core.Do("annots.delete", new { ids = new[] { id } });
            SelectedAnnotation = null;
            AnnotationsChanged?.Invoke();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.Key == Key.Space) _spaceDown = false;
        base.OnKeyUp(e);
    }
}
