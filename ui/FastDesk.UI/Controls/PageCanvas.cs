using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FastDesk.Core;
using FastDesk.UI.Services;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;
using Page = FastDesk.Core.Page;

namespace FastDesk.UI.Controls;

public enum Tool { Select, Sticky, Highlight, Text, Rect, Ellipse, Line, Arrow, Stamp, ImageStamp, Mask, Crop, Region }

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

    /// <summary>An annotation was copied / cut (Ctrl+V pastes it rather than a picture).</summary>
    public static bool HasClipboard => _clipboard is not null;

    /// <summary>A region was copied: Ctrl+V now pastes the picture, not an older copied annotation.</summary>
    public static void ForgetClipboard() => _clipboard = null;

    public event Action? AnnotationsChanged;
    public event Action<CropRect>? CropRequested;
    /// <summary>Ctrl+C (or the menu) on a selected region: the rectangle in displayed page points.</summary>
    public event Action<SKRect>? RegionCopyRequested;

    /// <summary>The area picked with the 영역 선택 tool, in source page space (kept until the page changes).</summary>
    private SKRect? _region;
    public bool HasRegion => _region is not null;

    /// <summary>The selected region in displayed page points (rotation and crop applied).</summary>
    public SKRect? RegionDisplay
    {
        get
        {
            if (_region is not { } r || _page is null) return null;
            var (m, _, _) = Paint.PageMatrix(_page, 1f);
            return m.MapRect(r).Standardized;
        }
    }

    public void ClearRegion() { _region = null; InvalidateVisual(); }

    public void CopyRegion() { if (RegionDisplay is { } r) RegionCopyRequested?.Invoke(r); }

    private void RegionMenu()
    {
        var m = new ContextMenu();
        var copy = new MenuItem { Header = L.T("선택 영역 복사"), InputGestureText = "Ctrl+C", Icon = MainWindow.MenuIcon("\uE8C8") };
        copy.Click += (_, _) => CopyRegion();
        var clear = new MenuItem { Header = L.T("선택 해제"), InputGestureText = "Esc", Icon = MainWindow.MenuIcon("\uE711") };
        clear.Click += (_, _) => ClearRegion();
        m.Items.Add(copy);
        m.Items.Add(clear);
        m.IsOpen = true;
    }

    /// <summary>Last mouse position over the page (paste goes there), in screen coordinates.</summary>
    private Point? _hover;

    /// <summary>
    /// Paste a picture onto this page as an image annotation: <paramref name="wPt"/> × <paramref name="hPt"/>
    /// as displayed, centred on the mouse (or the middle of the view), kept inside the page.
    /// The blob must already be turned to match the page's rotation.
    /// </summary>
    public void PasteImage(string blob, double wPt, double hPt)
    {
        if (_core is null || _page is null) return;
        var (dm, dw, dh) = Paint.PageMatrix(_page, 1f);
        // fit on the page
        double s = Math.Min(1, Math.Min(dw * 0.95 / wPt, dh * 0.95 / hPt));
        wPt *= s; hPt *= s;
        var at = _hover is { } hp && hp.X >= 0 && hp.Y >= 0 && hp.X <= ActualWidth && hp.Y <= ActualHeight
            ? hp : new Point(ActualWidth / 2, ActualHeight / 2);
        float cx = (float)((at.X - _pan.X) / _zoom), cy = (float)((at.Y - _pan.Y) / _zoom);
        cx = (float)Math.Clamp(cx, wPt / 2, dw - wPt / 2);
        cy = (float)Math.Clamp(cy, hPt / 2, dh - hPt / 2);
        dm.TryInvert(out var inv);
        // the picture keeps its own width × height; on a turned page it is turned back so it reads upright
        var c = inv.MapPoint(new SKPoint(cx, cy));
        Commit(new Annotation { Kind = "stamp", Style = "image", ImageBlob = blob, X = c.X - wPt / 2, Y = c.Y - hPt / 2, W = wPt, H = hPt, Text = "",
            Angle = UprightAngle != 0 ? UprightAngle : null });
        Tool = Tool.Select;
        InvalidateVisual();
    }
    public event Action<float>? ZoomChanged;
    /// <summary>Right-click on the page outside annotations (screen point).</summary>
    public event Action<Point>? PageMenuRequested;
    /// <summary>Previous (-1) / next (+1) page: wheel past the page end, or wheel / arrow keys in read-only mode.</summary>
    public event Action<int>? FlipRequested;
    public event Action? OpenRequested;

    private enum Drag { None, Pan, Create, MoveAnn, ResizeAnn }
    /// <summary>The handle being dragged: 0–3 corners (TL, TR, BR, BL), 4–7 edges (T, R, B, L).</summary>
    private int _handle;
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
        bool turned = _page is not null && _page.Id != page.Id;
        if (turned) _region = null;
        _page = page;
        _anns = anns;
        _numbering = numbering;
        _pageIndex = index;
        _pageTotal = total;
        if (SelectedAnnotation is { } s && anns.All(a => a.Id != s)) SelectedAnnotation = null;
        if (refit || sizeChanged) _fitPending = true;
        else if (turned && _enter != 0 && ActualHeight > 0)
        {
            // turned by the wheel: either way the page shows from its top
            var (_, _, dh) = Paint.PageMatrix(page, _zoom);
            _pan.Y = dh <= ActualHeight - 40 ? (float)(ActualHeight - dh) / 2 : 20;
        }
        _enter = 0;
        InvalidateVisual();
    }

    /// <summary>Wheel page turn in progress: +1 = show the next page from its top, -1 = the previous from its bottom.</summary>
    private int _enter;
    private long _wheelLockUntil;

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
            ? Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
                // Ctrl+drag copies: the original stays, the copy follows the mouse
                ? _anns.Concat(_anns.Where(a => a.Id == sid).Select(a => { var m = Moved(a, _curSrc.X - _downSrc.X, _curSrc.Y - _downSrc.Y); m.Id = -1; return m; })).ToList()
                : _anns.Select(a => a.Id == sid ? Moved(a, _curSrc.X - _downSrc.X, _curSrc.Y - _downSrc.Y) : a).ToList()
            : _anns;
        if (_drag == Drag.ResizeAnn && Selected is { } ra && Resized(ra) is { } rr) shown = shown.Select(a => a.Id == ra.Id ? rr : a).ToList();
        if (_override is { } ov) shown = shown.Select(a => a.Id == ov.Id ? ov : a).ToList();
        if (_inline?.Editing is { } ed) shown = shown.Where(a => a.Id != ed.Id).ToList();
        Paint.Annotations(c, shown, StampImage, SelectedAnnotation);
        DrawHandles(c, shown);
        if (_drag == Drag.Create) DrawPreview(c);
        else if (_region is { } rg)
        {
            // the picked area: tinted, dashed, until another drag, Esc or a page turn
            using var fill = new SKPaint { Color = new SKColor(0x19, 0x76, 0xd2, 28) };
            using var edge = new SKPaint { Color = new SKColor(0x19, 0x76, 0xd2), IsStroke = true, StrokeWidth = 1.5f / _zoom, PathEffect = SKPathEffect.CreateDash(new[] { 6f / _zoom, 4f / _zoom }, 0), IsAntialias = true };
            c.DrawRect(rg, fill);
            c.DrawRect(rg, edge);
        }
        c.Restore();

        _inline?.Place();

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
        if (_tiles is null || _core is null) return null;
        // A big picture (a pasted region) spans several tiles: put them together once, at the
        // sharpest level that stays a reasonable size.
        var size = PictureSize(blob);
        byte level = 2;
        if (size is { } sz)
            while (level > 0 && TileImages.LevelDims(sz.W, sz.H, level) is var (w, h, _, _) && Math.Max(w, h) > 2048) level--;
        var (pw, ph, cols, rows) = size is { } z ? TileImages.LevelDims(z.W, z.H, level) : (0, 0, 1, 1);
        if (cols * rows == 1)
        {
            var img = _tiles.Get(blob, 0, level);
            if (img is not null) _stampImages[blob] = img;
            return img;
        }
        var parts = new List<(int X, int Y, SKImage Img)>();
        for (int ty = 0; ty < rows; ty++)
            for (int tx = 0; tx < cols; tx++)
            {
                var t = _tiles.Get(blob, 0, level, (uint)tx, (uint)ty);
                if (t is null) return null; // not all there yet: the next tile_ready repaints
                parts.Add((tx * TileImages.Tile, ty * TileImages.Tile, t));
            }
        using var surface = SKSurface.Create(new SKImageInfo(pw, ph, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        foreach (var (x, y, t) in parts) surface.Canvas.DrawImage(t, x, y);
        var whole = surface.Snapshot();
        _stampImages[blob] = whole;
        return whole;
    }

    private readonly Dictionary<string, (double W, double H)?> _pictureSizes = new();

    /// <summary>Page size (points) of a picture blob, as the core's tile pyramid sees it.</summary>
    private (double W, double H)? PictureSize(string blob)
    {
        if (_pictureSizes.TryGetValue(blob, out var s)) return s;
        (double, double)? r = null;
        try
        {
            var n = _core!.CallRaw("blobs.page_size", new { blob });
            if (n is not null) r = (n["width"]!.GetValue<double>(), n["height"]!.GetValue<double>());
        }
        catch (CoreException) { }
        _pictureSizes[blob] = r;
        return r;
    }

    // ------------------------------------------------------------------ resize handles

    /// <summary>Boxes that can be resized by dragging: pasted pictures, stamps, shapes, notes, masks, text.</summary>
    private static bool Resizable(Annotation a) =>
        a.X is not null && a.Y is not null && a.W is > 0 && a.H is > 0 && a.Kind is not ("line" or "highlight");

    private SKPoint[] HandlePoints(Annotation a)
    {
        float x = (float)a.X!.Value, y = (float)a.Y!.Value, w = (float)a.W!.Value, h = (float)a.H!.Value;
        var c = new SKPoint(x + w / 2, y + h / 2);
        double ang = AngleOf(a);
        return new[]
        {
            new SKPoint(x, y), new SKPoint(x + w, y), new SKPoint(x + w, y + h), new SKPoint(x, y + h),
            new SKPoint(x + w / 2, y), new SKPoint(x + w, y + h / 2), new SKPoint(x + w / 2, y + h), new SKPoint(x, y + h / 2),
        }.Select(p => Turn(p, c, ang)).ToArray();
    }

    private int? HandleAt(SKPoint src)
    {
        if (Selected is not { } a || !Resizable(a)) return null;
        float r = 7f / _zoom; // grab radius in page units
        var pts = HandlePoints(a);
        for (int i = 0; i < pts.Length; i++)
            if (Math.Abs(pts[i].X - src.X) <= r && Math.Abs(pts[i].Y - src.Y) <= r) return i;
        return null;
    }

    private Cursor HandleCursor(int h)
    {
        // which way the handle runs on screen depends on the page's rotation
        bool turned = _page is not null && (((int)_page.Rotation % 180) + 180) % 180 != 0;
        return h switch
        {
            0 or 2 => turned ? Cursors.SizeNESW : Cursors.SizeNWSE,
            1 or 3 => turned ? Cursors.SizeNWSE : Cursors.SizeNESW,
            4 or 6 => turned ? Cursors.SizeWE : Cursors.SizeNS,
            _ => turned ? Cursors.SizeNS : Cursors.SizeWE,
        };
    }

    /// <summary>
    /// The selected box with the dragged handle moved to the mouse: it grows or shrinks only in the
    /// direction it is pulled (the opposite side stays). With Ctrl held the proportions are kept
    /// (2026-12-25 利用者の要望): a corner scales from the opposite corner, a side scales the other
    /// direction by the same factor around the box's middle. Every box keeps at least a few points.
    /// </summary>
    private Annotation? Resized(Annotation a)
    {
        if (!Resizable(a)) return null;
        double ox0 = a.X!.Value, oy0 = a.Y!.Value, ow = a.W!.Value, oh = a.H!.Value;
        double x0 = ox0, y0 = oy0, x1 = ox0 + ow, y1 = oy0 + oh;
        // the drag measured in the item's own frame (a turned stamp / text)
        double ang = AngleOf(a);
        var d0 = Turn(new SKPoint(_curSrc.X - _downSrc.X, _curSrc.Y - _downSrc.Y), new SKPoint(0, 0), -ang);
        double dx = d0.X, dy = d0.Y;
        bool keep = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool left = _handle is 0 or 3 or 7, right = _handle is 1 or 2 or 5;
        bool top = _handle is 0 or 1 or 4, bottom = _handle is 2 or 3 or 6;
        if (left) x0 += dx;
        if (right) x1 += dx;
        if (top) y0 += dy;
        if (bottom) y1 += dy;
        const double min = 4;
        if (keep)
        {
            // scale factor from the dragged side(s); the larger change wins on a corner
            double sx = (x1 - x0) / ow, sy = (y1 - y0) / oh;
            double k = _handle < 4 ? (Math.Abs(sx - 1) >= Math.Abs(sy - 1) ? sx : sy) : (left || right ? sx : sy);
            k = Math.Max(k, min / Math.Min(ow, oh));
            double w = ow * k, h = oh * k;
            if (_handle < 4)
            {
                // the opposite corner stays
                if (left) x0 = ox0 + ow - w; else x0 = ox0;
                if (top) y0 = oy0 + oh - h; else y0 = oy0;
            }
            else if (left || right)
            {
                x0 = left ? ox0 + ow - w : ox0;
                y0 = oy0 + (oh - h) / 2; // grows evenly up and down
            }
            else
            {
                y0 = top ? oy0 + oh - h : oy0;
                x0 = ox0 + (ow - w) / 2; // grows evenly left and right
            }
            x1 = x0 + w; y1 = y0 + h;
        }
        else
        {
            if (x1 - x0 < min) { if (left) x0 = x1 - min; else x1 = x0 + min; }
            if (y1 - y0 < min) { if (top) y0 = y1 - min; else y1 = y0 + min; }
        }
        var m = a.ToPayload();
        m.Id = a.Id;
        if (ang != 0)
        {
            // the box changed in its own frame: move its centre the turned way
            var oc = new SKPoint((float)(ox0 + ow / 2), (float)(oy0 + oh / 2));
            var nc = new SKPoint((float)((x0 + x1) / 2), (float)((y0 + y1) / 2));
            var shift = Turn(new SKPoint(nc.X - oc.X, nc.Y - oc.Y), new SKPoint(0, 0), ang);
            double w = x1 - x0, h = y1 - y0;
            x0 = oc.X + shift.X - w / 2; y0 = oc.Y + shift.Y - h / 2; x1 = x0 + w; y1 = y0 + h;
        }
        m.X = x0; m.Y = y0; m.W = x1 - x0; m.H = y1 - y0;
        return m;
    }

    private void DrawHandles(SKCanvas c, IReadOnlyList<Annotation> shown)
    {
        if (Tool != Tool.Select || _drag is Drag.MoveAnn || SelectedAnnotation is not { } id) return;
        if (shown.FirstOrDefault(a => a.Id == id) is not { } a || !Resizable(a)) return;
        float s = 4.5f / _zoom;
        using var fill = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var edge = new SKPaint { Color = new SKColor(0x19, 0x76, 0xd2), IsStroke = true, StrokeWidth = 1.5f / _zoom, IsAntialias = true };
        foreach (var p in HandlePoints(a))
        {
            var r = SKRect.Create(p.X - s, p.Y - s, s * 2, s * 2);
            c.DrawRect(r, fill);
            c.DrawRect(r, edge);
        }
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

    /// <summary>
    /// The dragged box. Shift keeps it square (a circle with the ellipse tool), Ctrl draws it out from
    /// the point first pressed — both together: a square / circle around that point (2026-12-25 利用者の要望).
    /// </summary>
    private SKRect DragRect()
    {
        float dx = _curSrc.X - _downSrc.X, dy = _curSrc.Y - _downSrc.Y;
        bool box = Tool is Tool.Rect or Tool.Ellipse or Tool.Mask or Tool.Text or Tool.Region or Tool.Crop;
        if (box && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            float m = Math.Max(Math.Abs(dx), Math.Abs(dy));
            dx = dx < 0 ? -m : m;
            dy = dy < 0 ? -m : m;
        }
        if (box && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            return new SKRect(_downSrc.X - Math.Abs(dx), _downSrc.Y - Math.Abs(dy), _downSrc.X + Math.Abs(dx), _downSrc.Y + Math.Abs(dy));
        return new SKRect(_downSrc.X, _downSrc.Y, _downSrc.X + dx, _downSrc.Y + dy).Standardized;
    }

    /// <summary>The end of a line being drawn: Shift snaps it to 0° / 45° / 90° …, Ctrl to every 15°.</summary>
    private SKPoint LineEnd()
    {
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift), ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (!shift && !ctrl) return _curSrc;
        double dx = _curSrc.X - _downSrc.X, dy = _curSrc.Y - _downSrc.Y, len = Math.Sqrt(dx * dx + dy * dy);
        double step = (shift ? 45 : 15) * Math.PI / 180;
        double a = Math.Round(Math.Atan2(dy, dx) / step) * step;
        return new SKPoint((float)(_downSrc.X + len * Math.Cos(a)), (float)(_downSrc.Y + len * Math.Sin(a)));
    }

    private void DrawPreview(SKCanvas c)
    {
        var a = BuildAnnotation(preview: true);
        if (a is not null) Paint.Annotation(c, a, StampImage);
        if (Tool is Tool.Crop or Tool.Region)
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
                var end = LineEnd();
                return new Annotation
                {
                    Kind = "line", X1 = _downSrc.X, Y1 = _downSrc.Y, X2 = end.X, Y2 = end.Y, Stroke = st.MainHex, Width = st.Width,
                    Dash = st.DashValue, ArrowStart = st.ArrowStart, ArrowEnd = st.ArrowEnd,
                };
            case Tool.Highlight:
            {
                // Shift / the 직선 option: a straight stroke (Shift also snaps it to 45° steps)
                var hl = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? LineEnd() : _curSrc;
                var pts = st.Straight || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                    ? new List<double[]> { new double[] { _downSrc.X, _downSrc.Y }, new double[] { hl.X, hl.Y } }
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
        else if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && _page is not null)
        {
            // Wheel alone turns the page (one notch = one page, even with a fast wheel);
            // Ctrl+wheel zooms, Shift+wheel scrolls sideways, dragging moves a zoomed page.
            _enter = 0;
            if (Environment.TickCount64 < _wheelLockUntil) { e.Handled = true; return; }
            _enter = e.Delta < 0 ? 1 : -1;
            _wheelLockUntil = Environment.TickCount64 + 200;
            FlipRequested?.Invoke(_enter);
        }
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
            if (SKRect.Create((float)x - 3, (float)y - 3, (float)w + 6, (float)h + 6).Contains(Local(_anns[i], src))) return _anns[i];
        }
        return null;
    }

    // ------------------------------------------------------------------ turned items

    private static double AngleOf(Annotation a) => a.Kind is "stamp" or "text" or "sticky" ? a.Angle ?? 0 : 0;

    private static SKPoint Centre(Annotation a)
    {
        var (x, y, w, h) = a.Bounds();
        return new SKPoint((float)(x + w / 2), (float)(y + h / 2));
    }

    private static SKPoint Turn(SKPoint p, SKPoint c, double deg)
    {
        if (deg == 0) return p;
        var (s, co) = Math.SinCos(deg * Math.PI / 180);
        double dx = p.X - c.X, dy = p.Y - c.Y;
        return new SKPoint((float)(c.X + dx * co - dy * s), (float)(c.Y + dx * s + dy * co));
    }

    /// <summary>A page point in the item's own (unturned) frame.</summary>
    private static SKPoint Local(Annotation a, SKPoint p) => Turn(p, Centre(a), -AngleOf(a));

    /// <summary>The page's user turn undone: new text / stamps / post-its read upright on a turned page.</summary>
    private double UprightAngle => _page is null ? 0 : ToolStyle.NormAngle(-_page.Rotation);

    /// <summary>
    /// Box of a new upright item whose top-left corner should sit where the page was clicked (as seen):
    /// on a turned page the item gets the opposite turn, so its centre is placed in shown space.
    /// </summary>
    private (double X, double Y) UprightTopLeft(SKPoint clickSrc, double w, double h)
    {
        if (_page is null || UprightAngle == 0) return (clickSrc.X, clickSrc.Y);
        var (m, _, _) = Paint.PageMatrix(_page, 1f);
        var d = m.MapPoint(clickSrc);
        m.TryInvert(out var inv);
        var c = inv.MapPoint(new SKPoint(d.X + (float)w / 2, d.Y + (float)h / 2));
        return (c.X - w / 2, c.Y - h / 2);
    }

    /// <summary>스포이드: the next left click on the page reports the colour under the mouse instead of drawing.</summary>
    public Action<string>? Eyedropper { get; set; }

    private string? ColourAt(Point p)
    {
        try
        {
            int w = (int)Math.Ceiling(ActualWidth), h = (int)Math.Ceiling(ActualHeight);
            if (w < 1 || h < 1) return null;
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(this);
            var px = new byte[4];
            rtb.CopyPixels(new Int32Rect(Math.Clamp((int)p.X, 0, w - 1), Math.Clamp((int)p.Y, 0, h - 1), 1, 1), px, 4, 0);
            return $"#{px[2]:x2}{px[1]:x2}{px[0]:x2}";
        }
        catch (Exception) { return null; }
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (Eyedropper is { } pick && e.ChangedButton == MouseButton.Left)
        {
            Eyedropper = null;
            Cursor = null;
            e.Handled = true;
            if (ColourAt(e.GetPosition(this)) is { } hex) pick(hex);
            return;
        }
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
        if (e.ChangedButton == MouseButton.Right && Tool == Tool.Region && _region is { } rg && rg.Contains(_downSrc))
        {
            RegionMenu();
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
                if (HandleAt(_downSrc) is { } h)
                {
                    _handle = h;
                    _curSrc = _downSrc;
                    _drag = Drag.ResizeAnn;
                    CaptureMouse();
                    return;
                }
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
                    Kind = "sticky", X = UprightTopLeft(_downSrc, st.BoxW, st.BoxH).X, Y = UprightTopLeft(_downSrc, st.BoxW, st.BoxH).Y, W = st.BoxW, H = st.BoxH, Text = text, Collapsed = false,
                    Angle = UprightAngle != 0 ? UprightAngle : null,
                    Color = st.MainHex, TextColor = ToolStyle.Hex(st.TextColor, 1), Size = st.FontSize,
                    Shape = st.Shape == "square" ? null : st.Shape, Border = st.BorderHex,
                });
                return;
            }
            case Tool.Text:
                // type straight onto the page: a blinking caret where it was clicked, Enter applies
                BeginInline(_downSrc, null);
                return;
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
                    Angle = ToolStyle.NormAngle(st.Angle + UprightAngle) is var sa && sa != 0 ? sa : null,
                });
                return;
            }
            case Tool.ImageStamp:
            {
                if (StampImageBlob is null) { MessageBox.Show(L.T("먼저 도장 이미지를 선택하세요.")); return; }
                float w = (float)Current.BoxW, h = w / StampImageAspect;
                Commit(new Annotation { Kind = "stamp", Style = "image", ImageBlob = StampImageBlob, X = _downSrc.X - w / 2, Y = _downSrc.Y - h / 2, W = w, H = h, Text = "",
                    Angle = ToolStyle.NormAngle(Current.Angle + UprightAngle) is var ia && ia != 0 ? ia : null });
                return;
            }
            default:
                if (Tool == Tool.Region) _region = null; // a new drag picks a new area
                _ink.Clear();
                _ink.Add(new double[] { _downSrc.X, _downSrc.Y });
                _drag = Drag.Create;
                CaptureMouse();
                return;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _hover = e.GetPosition(this);
        if (_drag == Drag.None && Tool == Tool.Select && _page is not null)
            Cursor = HandleAt(ToSource(e.GetPosition(this))) is { } hc ? HandleCursor(hc) : null;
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
        if (drag == Drag.ResizeAnn && Selected is { } ra)
        {
            if (Resized(ra) is { } r && (Math.Abs(_curSrc.X - _downSrc.X) + Math.Abs(_curSrc.Y - _downSrc.Y) > 0.5))
            {
                _core.UpdateAnnotation(ra.Id, r);
                AnnotationsChanged?.Invoke();
            }
            InvalidateVisual();
        }
        else if (drag == Drag.MoveAnn && SelectedAnnotation is not null && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && Selected is { } orig)
        {
            // Ctrl+drag: a copy goes where it is dropped, the original stays (like the desk)
            float dx = _curSrc.X - _downSrc.X, dy = _curSrc.Y - _downSrc.Y;
            if (Math.Abs(dx) + Math.Abs(dy) > 0.5)
            {
                var copy = Moved(orig, dx, dy);
                copy.Id = 0;
                Commit(copy);
            }
        }
        else if (drag == Drag.MoveAnn && SelectedAnnotation is { } id)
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
            if (Tool == Tool.Region)
            {
                var r = DragRect();
                r.Intersect(SKRect.Create(0, 0, (float)_page.Width, (float)_page.Height));
                _region = r.Width > 3 && r.Height > 3 ? r : null;
            }
            else if (Tool == Tool.Crop)
            {
                var r = DragRect();
                r.Intersect(SKRect.Create(0, 0, (float)_page.Width, (float)_page.Height));
                if (r.Width > 5 && r.Height > 5) CropRequested?.Invoke(new CropRect { X = r.Left, Y = r.Top, W = r.Width, H = r.Height });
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
        if (a.Kind == "text")
        {
            var at = new SKPoint((float)(a.X ?? 0), (float)(a.Y ?? 0));
            if (_page is not null && AngleOf(a) != 0)
            {
                // upright on screen: the editor goes to the corner shown top-left
                var (m, _, _) = Paint.PageMatrix(_page, 1f);
                var d = m.MapPoint(Centre(a));
                m.TryInvert(out var inv);
                at = inv.MapPoint(new SKPoint(d.X - (float)(a.W ?? 0) / 2, d.Y - (float)(a.H ?? 0) / 2));
            }
            BeginInline(at, a);
            return;
        }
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
    /// <summary>A picture pasted onto the page (영역 복사 / a copied image) — stored like an image stamp,
    /// but not one of the registered stamps, so it is called a picture.</summary>
    private bool IsPastedPicture(Annotation a)
    {
        if (a.Kind != "stamp" || a.Style != "image" || a.ImageBlob is not { } blob || _core is null) return false;
        try { return !StampLibrary.Load(_core).Any(s => s.Blob == blob); }
        catch (Exception) { return true; }
    }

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
        }, title: IsPastedPicture(a) ? L.T("그림 속성") : L.F("{0} 속성", ToolOptions.ToolName(tool)));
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

    // ------------------------------------------------------------------ text typed on the page

    private const float TextPad = 2; // Paint.TextBlock padding

    private InlineText? _inline;

    /// <summary>A borderless text box over the page (caret blinks at the click); Enter applies, Shift+Enter = new line, Esc cancels.</summary>
    private sealed class InlineText : System.Windows.Documents.Adorner
    {
        private readonly PageCanvas _owner;
        private readonly System.Windows.Media.VisualCollection _visuals;
        public readonly System.Windows.Controls.TextBox Box;
        public readonly SKPoint Src;
        public readonly float FontPt;
        public readonly Annotation? Editing;
        private Rect _at;

        public InlineText(PageCanvas owner, SKPoint src, float size, string color, string? fill, Annotation? editing, string? family = null) : base(owner)
        {
            _owner = owner;
            Src = src;
            FontPt = size;
            Editing = editing;
            var c = Paint.Color(color, SKColors.Black);
            var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue));
            System.Windows.Media.Brush bg = System.Windows.Media.Brushes.Transparent;
            if (fill is not null)
            {
                var f = Paint.Color(fill, SKColors.Transparent);
                bg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(f.Alpha, f.Red, f.Green, f.Blue));
            }
            Box = new System.Windows.Controls.TextBox
            {
                Style = (Style)Application.Current.FindResource("BareTextBox"), // no frame: the text is typed right on the page
                Text = editing?.Text ?? "",
                Background = bg,
                Foreground = brush,
                CaretBrush = brush,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                FontFamily = new System.Windows.Media.FontFamily(string.IsNullOrEmpty(family) ? "Malgun Gothic, Segoe UI, Yu Gothic UI, Microsoft YaHei UI" : family + ", Malgun Gothic, Segoe UI"),
                AcceptsReturn = false,
                AcceptsTab = false,
                TextWrapping = TextWrapping.NoWrap,
                MinWidth = 6,
                FocusVisualStyle = null,
            };
            _visuals = new System.Windows.Media.VisualCollection(this) { Box };
            Box.PreviewKeyDown += OnKey;
            // clicking elsewhere applies the text too (without pulling the focus back)
            Box.LostKeyboardFocus += (_, _) => _owner.EndInline(commit: true, refocus: false);
            Box.TextChanged += (_, _) => InvalidateMeasure();
        }

        private void OnKey(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { e.Handled = true; _owner.EndInline(commit: false, refocus: true); }
            else if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                e.Handled = true;
                int at = Box.CaretIndex;
                Box.SelectedText = "\n";
                Box.CaretIndex = at + 1;
            }
            else if (e.Key == Key.Enter)
            {
                // after the IME has put its last syllable into the text
                e.Handled = true;
                _owner.Dispatcher.BeginInvoke(() => _owner.EndInline(commit: true, refocus: true), System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        /// <summary>Follow zoom / pan: the text sits where the annotation will draw it.</summary>
        public void Place()
        {
            var m = _owner.ViewMatrix();
            var p = m.MapPoint(Src.X + TextPad, Src.Y + TextPad);
            float fs = Math.Max(1, FontPt * _owner._zoom);
            Box.FontSize = fs;
            // the TextBox draws its text about 2 DIP in from the left
            var at = new Rect(p.X - 2, p.Y - fs * 0.08, 0, 0);
            if (at != _at) { _at = at; InvalidateArrange(); }
        }

        protected override int VisualChildrenCount => _visuals.Count;
        protected override System.Windows.Media.Visual GetVisualChild(int index) => _visuals[index];

        protected override Size MeasureOverride(Size constraint)
        {
            Box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return Box.DesiredSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            Box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Box.Arrange(new Rect(_at.Location, new Size(Box.DesiredSize.Width + Box.FontSize, Box.DesiredSize.Height)));
            return finalSize;
        }
    }

    private void BeginInline(SKPoint src, Annotation? editing)
    {
        if (_core is null || _page is null) return;
        EndInline(commit: true, refocus: false);
        var layer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(this);
        if (layer is null) return;
        var st = Current;
        float size = (float)(editing?.Size ?? st.FontSize);
        _inline = new InlineText(this, src, size, editing?.Color ?? st.MainHex, editing is null ? st.FillHex : editing.Background, editing,
            editing is null ? st.Font : editing.Font);
        _inline.Place();
        layer.Add(_inline);
        SelectedAnnotation = editing?.Id;
        InvalidateVisual();
        var box = _inline.Box;
        Dispatcher.BeginInvoke(() =>
        {
            box.Focus();
            Keyboard.Focus(box);
            box.CaretIndex = box.Text.Length;
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Close the on-page editor; with <paramref name="commit"/> the typed text becomes (or updates) the text annotation.</summary>
    private void EndInline(bool commit, bool refocus)
    {
        if (_inline is not { } ed) return;
        _inline = null; // first: losing focus below must not end it twice
        System.Windows.Documents.AdornerLayer.GetAdornerLayer(this)?.Remove(ed);
        var text = ed.Box.Text.Replace("\r", "");
        if (commit && _core is not null && _page is not null && text.Trim().Length > 0)
        {
            using var font = new SKFont(Paint.For(text), ed.FontPt);
            var lines = text.Split('\n');
            float w = lines.Max(l => font.MeasureText(l)) + 2 * TextPad + ed.FontPt * 0.3f;
            float h = (lines.Length - 1) * ed.FontPt * 1.25f + ed.FontPt * 1.2f + 2 * TextPad;
            try
            {
                if (ed.Editing is { } a)
                {
                    var u = a.ToPayload();
                    u.Text = text;
                    u.W = Math.Max(a.W ?? 0, w);
                    u.H = Math.Max(a.H ?? 0, h);
                    _core.UpdateAnnotation(a.Id, u);
                    AnnotationsChanged?.Invoke();
                }
                else
                {
                    var st = Current;
                    var (tx, ty) = UprightTopLeft(ed.Src, w, h);
                    Commit(new Annotation
                    {
                        Kind = "text", X = tx, Y = ty, W = w, H = h, Text = text, Size = ed.FontPt, Color = st.MainHex,
                        Background = st.FillHex, Border = st.Border is null or "none" ? null : ToolStyle.Hex(st.Border, 1),
                        Font = string.IsNullOrEmpty(st.Font) ? null : st.Font,
                        Angle = UprightAngle != 0 ? UprightAngle : null,
                    });
                }
            }
            catch (CoreException ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "FastDesk"); }
        }
        InvalidateVisual();
        if (refocus && IsVisible) Focus();
    }

    /// <summary>Shift / Ctrl pressed or let go while drawing or resizing: show the new shape at once.</summary>
    private void ModifierChanged(KeyEventArgs e)
    {
        if (_drag is Drag.Create or Drag.ResizeAnn && e.Key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl) InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        ModifierChanged(e);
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
        if (ctrl && e.Key == Key.C && Tool == Tool.Region && _region is not null) { CopyRegion(); e.Handled = true; base.OnKeyDown(e); return; }
        if (e.Key == Key.Escape && _region is not null) { ClearRegion(); }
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
        ModifierChanged(e);
        if (e.Key == Key.Space) _spaceDown = false;
        base.OnKeyUp(e);
    }
}
