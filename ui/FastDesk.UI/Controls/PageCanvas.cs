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
    /// <summary>Options of every tool (colour, opacity, line style, shape, …).</summary>
    public Dictionary<Tool, ToolStyle> Styles { get; set; } = Enum.GetValues<Tool>().ToDictionary(t => t, ToolStyle.DefaultFor);
    public ToolStyle Current => Styles[Tool];
    public string? StampImageBlob { get; set; }
    public float StampImageAspect { get; set; } = 1;
    /// <summary>Read-only page (preview pane): no editing, wheel turns pages.</summary>
    public bool ReadOnly { get; set; }

    public long? SelectedAnnotation { get; private set; }
    /// <summary>Live preview of an annotation while its properties are being edited.</summary>
    private Annotation? _override;
    private static Annotation? _clipboard;

    public event Action? AnnotationsChanged;
    public event Action<CropRect>? CropRequested;
    public event Action<float>? ZoomChanged;
    /// <summary>Right-click on the page outside annotations (screen point).</summary>
    public event Action<Point>? PageMenuRequested;
    /// <summary>Read-only mode: wheel / arrow keys ask for the previous (-1) or next (+1) page.</summary>
    public event Action<int>? FlipRequested;
    public event Action? OpenRequested;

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
        if (_override is { } ov) shown = shown.Select(a => a.Id == ov.Id ? ov : a).ToList();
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

    private Annotation? BuildAnnotation(bool preview)
    {
        var r = DragRect();
        var st = Current;
        switch (Tool)
        {
            case Tool.Rect:
            case Tool.Ellipse:
                if (!preview && (r.Width < 3 || r.Height < 3)) return null;
                return new Annotation
                {
                    Kind = Tool == Tool.Rect ? "rect" : "ellipse", X = r.Left, Y = r.Top, W = r.Width, H = r.Height,
                    Stroke = st.MainHex, Width = st.Width, Fill = st.FillHex, Dash = st.DashValue,
                    Radius = Tool == Tool.Rect && st.Radius > 0 ? st.Radius : null,
                };
            case Tool.Mask:
                if (!preview && (r.Width < 3 || r.Height < 3)) return null;
                return new Annotation { Kind = "mask", X = r.Left, Y = r.Top, W = r.Width, H = r.Height, Color = ToolStyle.Hex(st.Color, 1) };
            case Tool.Line:
            case Tool.Arrow:
                if (!preview && SKPoint.Distance(_downSrc, _curSrc) < 3) return null;
                return new Annotation
                {
                    Kind = "line", X1 = _downSrc.X, Y1 = _downSrc.Y, X2 = _curSrc.X, Y2 = _curSrc.Y, Stroke = st.MainHex, Width = st.Width,
                    Dash = st.DashValue, ArrowStart = st.ArrowStart, ArrowEnd = st.ArrowEnd,
                };
            case Tool.Highlight:
            {
                var pts = st.Straight || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                    ? new List<double[]> { new double[] { _downSrc.X, _downSrc.Y }, new double[] { _curSrc.X, _curSrc.Y } }
                    : _ink.ToList();
                if (pts.Count < 2) return null;
                return new Annotation { Kind = "highlight", Points = pts, Color = st.MainHex, Width = st.Width };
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
        if (ReadOnly && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            FlipRequested?.Invoke(e.Delta > 0 ? -1 : 1);
            e.Handled = true;
            return;
        }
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
        if (ReadOnly)
        {
            if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2) { OpenRequested?.Invoke(); return; }
            if (e.ChangedButton == MouseButton.Right) { PageMenuRequested?.Invoke(_downScreen); return; }
            if (e.ChangedButton == MouseButton.Left) { _drag = Drag.Pan; CaptureMouse(); }
            return;
        }
        if (e.ChangedButton == MouseButton.Right)
        {
            var hit = HitAnnotation(_downSrc);
            if (hit is not null) ShowAnnotationMenu(hit);
            else PageMenuRequested?.Invoke(_downScreen);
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
                var st = Current;
                var text = Dialogs.Prompt(Window.GetWindow(this), L.T("포스트잇"), L.T("메모 내용:"), "", multiline: true);
                if (text is null) return;
                Commit(new Annotation
                {
                    Kind = "sticky", X = _downSrc.X, Y = _downSrc.Y, W = st.BoxW, H = st.BoxH, Text = text, Collapsed = false,
                    Color = st.MainHex, TextColor = ToolStyle.Hex(st.TextColor, 1), Size = st.FontSize,
                    Shape = st.Shape == "square" ? null : st.Shape, Border = st.BorderHex,
                });
                return;
            }
            case Tool.Stamp:
            {
                var st = Current;
                string text = "";
                if (st.StampStyle == "custom")
                {
                    text = st.StampText.Length > 0 ? st.StampText : Dialogs.Prompt(Window.GetWindow(this), L.T("도장"), L.T("도장 문구:"), L.T("확인")) ?? "";
                    if (text.Length == 0) return;
                }
                float w = (float)(140 * st.Scale), h = (float)(60 * st.Scale);
                Commit(new Annotation
                {
                    Kind = "stamp", X = _downSrc.X - w / 2, Y = _downSrc.Y - h / 2, W = w, H = h, Style = st.StampStyle, Color = st.MainHex, Text = text,
                    Date = st.StampDate || st.StampStyle == "date" ? DateTime.Now.ToString("yyyy-MM-dd") : null,
                });
                return;
            }
            case Tool.ImageStamp:
            {
                if (StampImageBlob is null) { MessageBox.Show(L.T("먼저 도장 이미지를 선택하세요.")); return; }
                float w = (float)Current.BoxW, h = w / StampImageAspect;
                Commit(new Annotation { Kind = "stamp", Style = "image", ImageBlob = StampImageBlob, X = _downSrc.X - w / 2, Y = _downSrc.Y - h / 2, W = w, H = h, Text = "" });
                return;
            }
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
                var st = Current;
                float size = (float)st.FontSize;
                var r = DragRect();
                if (r.Width < 20) r = SKRect.Create(r.Left, r.Top, 200, Math.Max(r.Height, size * 2));
                var text = Dialogs.Prompt(Window.GetWindow(this), L.T("텍스트 상자"), L.T("텍스트:"), "", multiline: true);
                if (!string.IsNullOrEmpty(text))
                    Commit(new Annotation
                    {
                        Kind = "text", X = r.Left, Y = r.Top, W = r.Width, H = Math.Max(r.Height, size * 1.6f), Text = text, Size = size, Color = st.MainHex,
                        Background = st.FillHex, Border = st.Border is null or "none" ? null : ToolStyle.Hex(st.Border, 1),
                    });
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
        void Item(string header, Action act, string? gesture = null)
        {
            var mi = new System.Windows.Controls.MenuItem { Header = header, InputGestureText = gesture ?? "" };
            mi.Click += (_, _) => { act(); AnnotationsChanged?.Invoke(); };
            menu.Items.Add(mi);
        }
        void Sep() => menu.Items.Add(new System.Windows.Controls.Separator());
        Item(L.T("속성…"), () => EditProperties(a));
        if (a.Kind == "sticky")
            Item(a.Collapsed == true ? L.T("펴기 (Expand)") : L.T("접기 (Fold)"), () =>
            {
                var u = a.ToPayload();
                u.Collapsed = !(a.Collapsed ?? false);
                _core.UpdateAnnotation(a.Id, u);
            });
        if (a.Kind is "sticky" or "text" or "stamp") Item(L.T("텍스트 편집"), () => EditText(a));
        Sep();
        Item(L.T("잘라내기"), () => { _clipboard = a; _core.Do("annots.delete", new { ids = new[] { a.Id } }); }, "Ctrl+X");
        Item(L.T("복사"), () => _clipboard = a, "Ctrl+C");
        if (_clipboard is not null) Item(L.T("붙여넣기"), () => Paste(null), "Ctrl+V");
        Item(L.T("복제"), () => Paste(a), "Ctrl+D");
        Sep();
        Item(L.T("맨 앞으로"), () => _core.Do("annots.restack", new { id = a.Id, front = true }));
        Item(L.T("맨 뒤로"), () => _core.Do("annots.restack", new { id = a.Id, front = false }));
        var tool = ToolStyle.ToolFor(a);
        if (tool != Tool.Select)
        {
            Item(L.T("현재 도구 스타일 적용"), () => _core.UpdateAnnotation(a.Id, Styles[tool].ApplyTo(a)));
            Item(L.T("이 스타일을 도구 기본값으로"), () => Styles[tool] = MergeStyle(Styles[tool], ToolStyle.FromAnnotation(a)));
        }
        Sep();
        Item(L.T("삭제"), () => _core.Do("annots.delete", new { ids = new[] { a.Id } }), "Del");
        menu.IsOpen = true;
    }

    /// <summary>Keep tool-only settings (sizes, stamp image width) when adopting an annotation's look.</summary>
    private static ToolStyle MergeStyle(ToolStyle tool, ToolStyle from)
    {
        from.BoxW = tool.BoxW;
        from.BoxH = tool.BoxH;
        from.Straight = tool.Straight;
        from.Scale = tool.Scale;
        return from;
    }

    public Annotation? Selected => SelectedAnnotation is { } id ? _anns.FirstOrDefault(a => a.Id == id) : null;

    /// <summary>Property sheet of an annotation with live preview; committed as one undo step on close.</summary>
    public void EditProperties(Annotation a)
    {
        if (_core is null) return;
        var tool = ToolStyle.ToolFor(a);
        if (!ToolOptions.HasOptions(tool)) return;
        var st = ToolStyle.FromAnnotation(a);
        bool dirty = false;
        var sheet = ToolOptions.Build(tool, st, () =>
        {
            dirty = true;
            _override = st.ApplyTo(a);
            InvalidateVisual();
        }, title: L.F("{0} 속성", ToolOptions.ToolName(tool)));
        ToolOptions.Show(this, sheet, System.Windows.Controls.Primitives.PlacementMode.MousePoint, () =>
        {
            var u = _override;
            _override = null;
            if (dirty && u is not null)
            {
                try { _core.UpdateAnnotation(a.Id, u); } catch (CoreException) { }
                AnnotationsChanged?.Invoke();
            }
            InvalidateVisual();
        });
    }

    public void CopySelected(bool cut)
    {
        if (_core is null || Selected is not { } a) return;
        _clipboard = a;
        if (cut)
        {
            _core.Do("annots.delete", new { ids = new[] { a.Id } });
            SelectedAnnotation = null;
            AnnotationsChanged?.Invoke();
        }
    }

    /// <summary>Paste the clipboard (or duplicate <paramref name="source"/>) slightly offset, onto this page.</summary>
    public void Paste(Annotation? source)
    {
        if (_core is null || _page is null || (source ?? _clipboard) is not { } a) return;
        var copy = Moved(a, 12, 12);
        copy.Id = 0;
        copy.PageId = _page.Id;
        if (source is null) _clipboard = copy;
        Commit(copy);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Space && !ReadOnly) _spaceDown = true;
        if (ReadOnly)
        {
            // Space / Shift+Space turn pages in the preview (like a viewer)
            if (e.Key == Key.Space) { FlipRequested?.Invoke(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1); e.Handled = true; return; }
            if (e.Key is Key.Right or Key.Down or Key.PageDown) { FlipRequested?.Invoke(1); e.Handled = true; }
            if (e.Key is Key.Left or Key.Up or Key.PageUp) { FlipRequested?.Invoke(-1); e.Handled = true; }
            if (e.Key == Key.Enter) { OpenRequested?.Invoke(); e.Handled = true; }
            base.OnKeyDown(e);
            return;
        }
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (ctrl && e.Key == Key.C) { CopySelected(cut: false); e.Handled = true; }
        if (ctrl && e.Key == Key.X) { CopySelected(cut: true); e.Handled = true; }
        if (ctrl && e.Key == Key.V) { Paste(null); e.Handled = true; }
        if (ctrl && e.Key == Key.D && Selected is { } dup) { Paste(dup); e.Handled = true; }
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
