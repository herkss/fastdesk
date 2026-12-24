using System.Windows;
using System.Windows.Input;
using FastDesk.Core;
using FastDesk.UI.Services;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;

namespace FastDesk.UI.Controls;

/// <summary>
/// DocuWorks-style desk: cards on an infinite zoom/pan plane. Only cards intersecting the
/// viewport are drawn (culling), thumbnails come from the non-blocking tile cache, and all
/// edits are committed to the core in one call on mouse-up.
/// </summary>
public sealed class DeskCanvas : SKElement
{
    public const float CardW = 150, CardH = 200, LabelH = 26;

    private List<DeskDocument> _docs = new();
    private readonly HashSet<long> _selected = new();
    private TileImages? _tiles;

    // view transform: screen = world * zoom + pan (in DIPs)
    private float _zoom = 1f;
    private SKPoint _pan = new(0, 0);

    private enum Drag { None, Pan, Move, Band }
    private Drag _drag;
    private Point _down;
    private SKPoint _downWorld;
    private SKPoint _moveDelta;
    private SKRect _band;
    private bool _spaceDown;
    /// <summary>Ctrl+click on a card: toggle its selection on mouse-up unless it was dragged (Ctrl+drag = copy).</summary>
    private long? _ctrlToggle;
    /// <summary>Card the dragged cards would be bound into (drawn darkened).</summary>
    private long? _bindTarget;

    public event Action<DeskDocument>? OpenRequested;
    public event Action<IReadOnlyList<(long Id, double X, double Y)>>? MoveCommitted;
    /// <summary>(dragged ids, target id) — dropping cards onto another card binds them.</summary>
    public event Action<IReadOnlyList<long>, long>? BindRequested;
    /// <summary>(files, drop point, binder under the cursor or null).</summary>
    public event Action<string[], SKPoint, long?>? FilesDropped;
    /// <summary>Selected cards were dragged out of the desk (to Explorer, the desktop, a mail…).</summary>
    public event Action<IReadOnlyList<long>>? DragOutRequested;
    /// <summary>Ctrl+drag: copies of the given cards at the given positions.</summary>
    public event Action<IReadOnlyList<(long Id, double X, double Y)>>? CopyRequested;
    private long? _dropTarget;
    public event Action? SelectionChanged;
    public event Action<DeskDocument?, Point>? ContextRequested;

    public DeskCanvas()
    {
        Focusable = true;
        AllowDrop = true;
        Cursor = Cursors.Arrow;
        // Repaint with the new palette when the theme changes (subscribed only while on screen).
        Action repaint = InvalidateVisual;
        Loaded += (_, _) => { Themes.Changed += repaint; Appearance.Changed += repaint; };
        Unloaded += (_, _) => { Themes.Changed -= repaint; Appearance.Changed -= repaint; };
    }

    public void Attach(TileImages tiles) => _tiles = tiles;

    /// <summary>A collaborator's shared canvas: look, select, turn pages — no moving, binding, renaming or dropping.</summary>
    public bool ReadOnly
    {
        get => _readOnly;
        set { _readOnly = value; AllowDrop = !value; }
    }
    private bool _readOnly;

    /// <summary>Pages of a document (for flipping a card with the ‹ 1/10 › pager).</summary>
    public Func<long, List<Page>>? PageSource { get; set; }
    /// <summary>The page shown on a card changed (card, 0-based page).</summary>
    public event Action<DeskDocument, int>? PageShown;
    private readonly Dictionary<long, int> _shownPage = new();
    private readonly Dictionary<long, List<Page>> _pageCache = new();

    /// <summary>0-based page a card currently shows.</summary>
    public int ShownPage(long id) => _shownPage.GetValueOrDefault(id);

    private Page? Shown(DeskDocument d)
    {
        int i = ShownPage(d.Id);
        if (i == 0 || PageSource is null) return d.Cover;
        if (!_pageCache.TryGetValue(d.Id, out var pages))
        {
            try { pages = PageSource(d.Id); } catch (CoreException) { pages = new(); }
            _pageCache[d.Id] = pages;
        }
        return i < pages.Count ? pages[i] : d.Cover;
    }

    /// <summary>Pages of a card changed (or arrived): ask <see cref="PageSource"/> again.</summary>
    public void ForgetPages(long id)
    {
        _pageCache.Remove(id);
        InvalidateVisual();
    }

    /// <summary>Show page <paramref name="i"/> of a card (clamped).</summary>
    public void ShowPage(long id, int i)
    {
        if (Find(id) is not { } d) return;
        i = (int)Math.Clamp(i, 0, Math.Max(0, d.PageCount - 1));
        if (i == ShownPage(id)) return;
        _shownPage[id] = i;
        InvalidateVisual();
        PageShown?.Invoke(d, i);
    }

    /// <summary>The ‹ n/N › pager on top of a multi-page card: whole pill, left and right arrow zones (world).</summary>
    private static (SKRect Pill, SKRect Prev, SKRect Next, string Text) Pager(SKRect fit, int index, long count)
    {
        var text = $"{index + 1}/{count}";
        using var f = new SKFont(SKTypeface.Default, 9);
        float w = f.MeasureText(text) + 30, h = 14;
        var pill = SKRect.Create(fit.MidX - w / 2, fit.Top + 4, w, h);
        return (pill, SKRect.Create(pill.Left, pill.Top - 3, 15, h + 6), SKRect.Create(pill.Right - 15, pill.Top - 3, 15, h + 6), text);
    }

    /// <summary>Paper clip on a binder's top-left corner (local units, about 9 × 24).</summary>
    private static readonly SKPath ClipPath = SKPath.ParseSvgPathData(
        "M3 17 L3 5 A2.2 2.2 0 0 1 7.4 5 L7.4 19 A3.7 3.7 0 0 1 0 19 L0 3.8 A3.8 3.8 0 0 1 7.6 3.8");

    public IReadOnlyCollection<long> Selected => _selected;
    public IEnumerable<DeskDocument> SelectedDocs => _docs.Where(d => _selected.Contains(d.Id));
    public float Zoom => _zoom;

    public void SetDocuments(List<DeskDocument> docs, bool keepSelection = true)
    {
        _docs = docs.OrderBy(d => d.Z).ToList();
        _pageCache.Clear();
        foreach (var d in _docs)
            if (_shownPage.TryGetValue(d.Id, out var i) && i >= d.PageCount) _shownPage[d.Id] = (int)Math.Max(0, d.PageCount - 1);
        if (!keepSelection) _selected.Clear();
        _selected.IntersectWith(_docs.Select(d => d.Id));
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    public void Select(IEnumerable<long> ids)
    {
        _selected.Clear();
        _selected.UnionWith(ids);
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    public DeskDocument? Find(long id) => _docs.FirstOrDefault(d => d.Id == id);

    /// <summary>Double-click on a card's name: (card, name area in screen DIPs).</summary>
    public event Action<DeskDocument, Rect>? RenameRequested;
    /// <summary>Space pressed and released without panning (Shift held = backwards).</summary>
    public event Action<bool>? SpaceTapped;
    private bool _spacePanned;

    /// <summary>Screen rectangle (DIPs) of a card's name label, or null when off screen.</summary>
    public Rect? LabelRect(long id)
    {
        if (Find(id) is not { } d) return null;
        var r = new Rect((d.X + 4) * _zoom + _pan.X, (d.Y + CardH - LabelH) * _zoom + _pan.Y, (CardW - 8) * _zoom, LabelH * _zoom);
        return r.IntersectsWith(new Rect(0, 0, ActualWidth, ActualHeight)) ? r : null;
    }

    /// <summary>Desk (world) coordinates of a point on the control.</summary>
    public SKPoint ScreenToWorld(Point p) => ToWorld(p);

    /// <summary>Mouse position on the desk in world coordinates (for pasting), or null when outside.</summary>
    public SKPoint? MouseWorld()
    {
        var p = Mouse.GetPosition(this);
        return p.X >= 0 && p.Y >= 0 && p.X <= ActualWidth && p.Y <= ActualHeight ? ToWorld(p) : null;
    }

    public void SelectAll() => Select(_docs.Select(d => d.Id));

    public void Reveal(long id)
    {
        var d = _docs.FirstOrDefault(x => x.Id == id);
        if (d is null) return;
        _pan = new SKPoint((float)(ActualWidth / 2 - (d.X + CardW / 2) * _zoom), (float)(ActualHeight / 2 - (d.Y + CardH / 2) * _zoom));
        ClampPan();
        Select(new[] { id });
    }

    /// <summary>
    /// Screen position of the centre of the selected cards, when it is on screen: zooming keeps
    /// the selected document where it is (it grows "around" it) instead of drifting away.
    /// </summary>
    private Point? SelectionAnchor()
    {
        var sel = _docs.Where(d => _selected.Contains(d.Id)).ToList();
        if (sel.Count == 0) return null;
        double cx = (sel.Min(d => d.X) + sel.Max(d => d.X) + CardW) / 2;
        double cy = (sel.Min(d => d.Y) + sel.Max(d => d.Y) + CardH) / 2;
        var p = new Point(cx * _zoom + _pan.X, cy * _zoom + _pan.Y);
        return p.X >= 0 && p.Y >= 0 && p.X <= ActualWidth && p.Y <= ActualHeight ? p : null;
    }

    /// <summary>
    /// 화면 고정: the zoom stays exactly where it is — buttons, Ctrl+wheel, Ctrl+± and "전체 보기"
    /// do nothing (scrolling still works).
    /// </summary>
    public bool ZoomLocked { get; set; }
    /// <summary>A zoom was asked for while the view is locked.</summary>
    public event Action? ZoomBlocked;
    /// <summary>The zoom changed (for the % shown next to 화면 고정).</summary>
    public event Action? ZoomChanged;

    /// <summary>Set the zoom directly (restoring a locked view), keeping the top-left corner.</summary>
    public void SetZoom(float zoom)
    {
        _zoom = Math.Clamp(zoom, 0.05f, 8f);
        ClampPan();
        InvalidateVisual();
        ZoomChanged?.Invoke();
    }

    public void ZoomBy(float factor, Point? around = null)
    {
        if (ZoomLocked) { ZoomBlocked?.Invoke(); return; }
        var c = around ?? SelectionAnchor() ?? new Point(ActualWidth / 2, ActualHeight / 2);
        var w = ToWorld(c);
        _zoom = Math.Clamp(_zoom * factor, 0.05f, 8f);
        _pan = new SKPoint((float)c.X - w.X * _zoom, (float)c.Y - w.Y * _zoom);
        ClampPan();
        InvalidateVisual();
        ZoomChanged?.Invoke();
    }

    /// <summary>
    /// The desk is closed on the left and top (DocuWorks style): world x ≥ 0 and y ≥ 0 only,
    /// so the view may never show anything left of or above the origin.
    /// </summary>
    private void ClampPan()
    {
        _pan.X = Math.Min(_pan.X, 0);
        _pan.Y = Math.Min(_pan.Y, 0);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        ClampPan();
    }

    public void ZoomToFit()
    {
        if (ZoomLocked) { ZoomBlocked?.Invoke(); return; }
        if (_docs.Count == 0 || ActualWidth < 10) return;
        // Fit from the desk corner (0,0) — the closed edges stay at the top-left of the view.
        float x1 = (float)_docs.Max(d => d.X) + CardW, y1 = (float)_docs.Max(d => d.Y) + CardH;
        _zoom = Math.Clamp(Math.Min((float)ActualWidth / (x1 + 30), (float)ActualHeight / (y1 + 30)), 0.05f, 2f);
        _pan = new SKPoint(0, 0);
        InvalidateVisual();
        ZoomChanged?.Invoke();
    }

    private SKPoint ToWorld(Point p) => new((float)((p.X - _pan.X) / _zoom), (float)((p.Y - _pan.Y) / _zoom));

    /// <summary>Ctrl+drag copies: Ctrl held when the drag started or when the cards are dropped.</summary>
    private bool Copying => _drag == Drag.Move && _moved && CtrlCopy;
    private bool CtrlCopy => _ctrlAtDown || Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
    private bool _ctrlAtDown;
    private bool _moved;

    private SKRect CardRect(DeskDocument d, bool moved = false)
    {
        var off = moved ? _moveDelta : SKPoint.Empty;
        return SKRect.Create((float)d.X + off.X, (float)d.Y + off.Y, CardW, CardH);
    }

    private DeskDocument? HitTest(SKPoint w, bool skipSelected = false)
    {
        for (int i = _docs.Count - 1; i >= 0; i--)
        {
            var d = _docs[i];
            if (skipSelected && _selected.Contains(d.Id)) continue;
            if (Hits(d, w)) return d;
        }
        return null;
    }

    /// <summary>
    /// Only what is drawn takes the click: the paper (and a binder's sheets behind it) and the
    /// name under it — not the empty frame around a landscape page, which on overlapping cards
    /// used to hide the card that is visible underneath.
    /// </summary>
    private bool Hits(DeskDocument d, SKPoint w)
    {
        var r = CardRect(d);
        // big paper (A3) reaches beyond the card slot: test against that reach first
        if (!SKRect.Inflate(r, 80, 80).Contains(w)) return false;
        var fit = FitPage(d, new SKRect(r.Left, r.Top, r.Right, r.Bottom - LabelH));
        var paper = SKRect.Inflate(fit, 3, 3);
        if (d.IsBinder) paper = new SKRect(paper.Left, paper.Top - 8, paper.Right + 8, paper.Bottom);
        if (paper.Contains(w)) return true;
        if (_zoom <= 0.25f) return false; // names are not drawn that far out
        using var f = new SKFont(Paint.For(d.Name), 11.5f);
        float tw = Math.Min(f.MeasureText(d.Name), CardW - 12) + 14;
        return SKRect.Create(r.MidX - tw / 2, r.Bottom - LabelH, tw, LabelH).Contains(w);
    }

    /// <summary>How many cards are under the point (2+ = overlapping cards: show the red pick dot).</summary>
    private int HitCount(SKPoint w)
    {
        int n = 0;
        foreach (var d in _docs)
            if (Hits(d, w) && ++n > 1) break;
        return n;
    }

    // Overlapping cards: a red dot marks the cursor tip and the card it would pick is outlined.
    private SKPoint? _pick;
    private long? _pickId;

    private void UpdatePick(Point p)
    {
        var w = ToWorld(p);
        SKPoint? pick = null;
        long? id = null;
        if (HitCount(w) > 1)
        {
            pick = w;
            id = HitTest(w)?.Id;
        }
        if (pick is null && _pick is null) return;
        _pick = pick;
        _pickId = id;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_pick is null) return;
        _pick = null;
        _pickId = null;
        InvalidateVisual();
    }

    // ------------------------------------------------------------------ painting

    protected override void OnPaintSurface(SKPaintSurfaceEventArgs e)
    {
        var c = e.Surface.Canvas;
        float dpi = ActualWidth > 0 ? e.Info.Width / (float)ActualWidth : 1f;
        var theme = Themes.Current;
        c.Clear(theme.Sk(theme.DeskBg));
        c.Scale(dpi);
        c.Save();
        c.Translate(_pan.X, _pan.Y);
        c.Scale(_zoom);

        var view = SKRect.Create(-_pan.X / _zoom, -_pan.Y / _zoom, (float)ActualWidth / _zoom, (float)ActualHeight / _zoom);
        DrawGrid(c, view);

        var accent = theme.Sk(theme.Accent);
        using var cardFill = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var shadow = new SKPaint { Color = new SKColor(0, 0, 0, (byte)(theme.Dark ? 110 : 34)), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 6), IsAntialias = true };
        using var border = new SKPaint { Color = new SKColor(0, 0, 0, 26), IsStroke = true, StrokeWidth = 1 / _zoom, IsAntialias = true };
        using var selPaint = new SKPaint { Color = accent, IsStroke = true, StrokeWidth = 2.5f / _zoom, IsAntialias = true };
        using var selHalo = new SKPaint { Color = accent.WithAlpha(40), IsAntialias = true };
        using var label = new SKPaint { Color = theme.Sk(theme.TextPrimary), IsAntialias = true };
        using var labelSel = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var pill = new SKPaint { Color = accent, IsAntialias = true };
        using var badge = new SKPaint { Color = new SKColor(0x1d, 0x1d, 0x1f, 170), IsAntialias = true };
        using var badgeText = new SKPaint { Color = SKColors.White, IsAntialias = true };
        float radius = (float)theme.RadiusCard;
        bool detailed = _zoom > 0.25f; // skip text at far zoom-out (500+ cards stay fluid)

        bool moving = _drag == Drag.Move && _moved;
        bool copying = Copying;
        void DrawCard(DeskDocument d, SKRect r, bool sel)
        {
            var thumbArea = new SKRect(r.Left, r.Top, r.Right, r.Bottom - LabelH);

            var page = Shown(d);
            var fit = FitPage(d, thumbArea);
            if (sel) c.DrawRoundRect(SKRect.Inflate(fit, 7, 7), radius + 4, radius + 4, selHalo);
            if (d.IsBinder)
            {
                // stacked sheets behind the cover
                for (int k = 2; k >= 1; k--)
                {
                    var back = fit;
                    back.Offset(k * 4, -k * 4);
                    c.DrawRoundRect(back, radius, radius, shadow);
                    c.DrawRoundRect(back, radius, radius, cardFill);
                    c.DrawRoundRect(back, radius, radius, border);
                }
            }
            var shadowRect = fit;
            shadowRect.Offset(0, 2.5f);
            c.DrawRoundRect(shadowRect, radius, radius, shadow);
            c.DrawRoundRect(fit, radius, radius, cardFill);
            if (page is not null && _tiles?.Get(page.Blob, page.SrcIndex, 0) is { } img)
            {
                c.Save();
                c.ClipRoundRect(new SKRoundRect(fit, radius, radius), antialias: true);
                var (m, w, h) = Paint.PageMatrix(page, 1f);
                float s = fit.Width / w;
                c.Translate(fit.Left, fit.Top);
                c.Scale(s);
                c.Concat(m);
                c.DrawImage(img, SKRect.Create(0, 0, (float)page.Width, (float)page.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                c.Restore();
            }
            c.DrawRoundRect(fit, radius, radius, border);
            if (d.IsBinder || d.PageCount > 1)
            {
                // paper clip on the top-left corner = several sheets held together (binder or multi-page)
                c.Save();
                c.Translate(fit.Left + 7, fit.Top - 7);
                c.RotateDegrees(-12);
                using var under = new SKPaint { Color = SKColors.White, IsStroke = true, StrokeWidth = 3.4f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                using var wire = new SKPaint { Color = theme.Sk(theme.Binder), IsStroke = true, StrokeWidth = 1.7f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                c.DrawPath(ClipPath, under);
                c.DrawPath(ClipPath, wire);
                c.Restore();
            }
            if (sel) c.DrawRoundRect(SKRect.Inflate(fit, 3, 3), radius + 2, radius + 2, selPaint);
            if (_dropTarget == d.Id)
            {
                // "drop here to add to this binder"
                using var dropFill = new SKPaint { Color = accent.WithAlpha(60), IsAntialias = true };
                c.DrawRoundRect(SKRect.Inflate(fit, 6, 6), radius + 5, radius + 5, dropFill);
                c.DrawRoundRect(SKRect.Inflate(fit, 6, 6), radius + 5, radius + 5, selPaint);
            }

            if (detailed && d.PageCount > 1)
            {
                // ‹ 1/10 › — click the arrows to turn the card's page
                int at = ShownPage(d.Id);
                var (pr, prev, next, pt) = Pager(fit, at, d.PageCount);
                using var pf = new SKFont(SKTypeface.Default, 9);
                c.DrawRoundRect(pr, 7, 7, badge);
                c.DrawText(pt, pr.MidX, pr.Bottom - 3.5f, SKTextAlign.Center, pf, badgeText);
                void Arrow(SKRect z, bool left, bool on)
                {
                    float cx = z.MidX + (left ? 1 : -1), cy = z.MidY, k = 3f;
                    using var path = new SKPath();
                    path.MoveTo(cx + (left ? k * 0.6f : -k * 0.6f), cy - k);
                    path.LineTo(cx - (left ? k * 0.6f : -k * 0.6f), cy);
                    path.LineTo(cx + (left ? k * 0.6f : -k * 0.6f), cy + k);
                    using var ap = new SKPaint { Color = SKColors.White.WithAlpha((byte)(on ? 255 : 80)), IsStroke = true, StrokeWidth = 1.4f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true };
                    c.DrawPath(path, ap);
                }
                Arrow(prev, true, at > 0);
                Arrow(next, false, at < d.PageCount - 1);
            }
            if (detailed)
            {
                using var f = new SKFont(Paint.For(d.Name), 11.5f);
                var name = Ellipsize(d.Name, f, CardW - 12);
                float baseline = r.Bottom - LabelH + 16;
                if (sel)
                {
                    // Finder-style selected filename pill
                    float tw = f.MeasureText(name);
                    c.DrawRoundRect(SKRect.Create(r.MidX - tw / 2 - 7, baseline - 12.5f, tw + 14, 17), 8.5f, 8.5f, pill);
                }
                c.DrawText(name, r.MidX, baseline, SKTextAlign.Center, f, sel ? labelSel : label);
                using var bf = new SKFont(SKTypeface.Default, 9);
                var pc = d.PageCount.ToString();
                float bw = bf.MeasureText(pc) + 10;
                var br = SKRect.Create(fit.Right - bw - 4, fit.Bottom - 16, bw, 12);
                c.DrawRoundRect(br, 6, 6, badge);
                c.DrawText(pc, br.MidX, br.Bottom - 3, SKTextAlign.Center, bf, badgeText);
                if (d.Tags.Count > 0)
                {
                    using var tf = new SKFont(Paint.For(string.Join("", d.Tags)), 8.5f);
                    using var tp = new SKPaint { Color = theme.Sk(theme.TextSecondary), IsAntialias = true };
                    c.DrawText(Ellipsize("#" + string.Join(" #", d.Tags), tf, CardW - 4), r.MidX, r.Bottom - 2, SKTextAlign.Center, tf, tp);
                }
            }
        }

        // Cards being dragged are drawn last (on top); while Ctrl-copying the originals stay put
        // and translucent copies follow the cursor.
        foreach (var d in _docs)
        {
            bool sel = _selected.Contains(d.Id);
            if (moving && sel && !copying) continue;
            var r = CardRect(d);
            if (!SKRect.Inflate(r, 80, 80).IntersectsWith(view)) continue; // viewport culling
            DrawCard(d, r, sel);
            if (_bindTarget == d.Id)
            {
                // "drop here to bind": the card underneath darkens
                var fit = FitPage(d, new SKRect(r.Left, r.Top, r.Right, r.Bottom - LabelH));
                using var dim = new SKPaint { Color = new SKColor(0, 0, 0, 105), IsAntialias = true };
                c.DrawRoundRect(SKRect.Inflate(fit, 2, 2), radius + 1, radius + 1, dim);
                c.DrawRoundRect(SKRect.Inflate(fit, 6, 6), radius + 5, radius + 5, selPaint);
            }
        }
        if (moving)
        {
            foreach (var d in _docs.Where(d => _selected.Contains(d.Id)))
            {
                var r = CardRect(d, moved: true);
                if (!SKRect.Inflate(r, 80, 80).IntersectsWith(view)) continue;
                using var layer = new SKPaint { Color = SKColors.White.WithAlpha(170) };
                if (copying) c.SaveLayer(layer);
                DrawCard(d, r, true);
                if (copying)
                {
                    c.Restore();
                    // "+" badge = copy
                    var fit = FitPage(d, new SKRect(r.Left, r.Top, r.Right, r.Bottom - LabelH));
                    using var plusBg = new SKPaint { Color = theme.Sk(theme.Accent), IsAntialias = true };
                    using var plus = new SKPaint { Color = SKColors.White, IsStroke = true, StrokeWidth = 2.2f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                    var pc = new SKPoint(fit.Right - 2, fit.Top + 2);
                    c.DrawCircle(pc, 10, plusBg);
                    c.DrawLine(pc.X - 5, pc.Y, pc.X + 5, pc.Y, plus);
                    c.DrawLine(pc.X, pc.Y - 5, pc.X, pc.Y + 5, plus);
                }
            }
        }

        if (_drag == Drag.Band)
        {
            using var bf = new SKPaint { Color = accent.WithAlpha(30), IsAntialias = true };
            using var bs = new SKPaint { Color = accent.WithAlpha(160), IsStroke = true, StrokeWidth = 1 / _zoom, IsAntialias = true };
            c.DrawRoundRect(_band.Standardized, 3 / _zoom, 3 / _zoom, bf);
            c.DrawRoundRect(_band.Standardized, 3 / _zoom, 3 / _zoom, bs);
        }
        if (_pick is { } pk && _drag == Drag.None)
        {
            var red = new SKColor(0xE5, 0x39, 0x35);
            if (_pickId is { } pid && Find(pid) is { } pd)
            {
                // the card the red dot will pick
                var r = CardRect(pd);
                var fit = FitPage(pd, new SKRect(r.Left, r.Top, r.Right, r.Bottom - LabelH));
                using var ring = new SKPaint { Color = red, IsStroke = true, StrokeWidth = 2f / _zoom, IsAntialias = true };
                c.DrawRoundRect(SKRect.Inflate(fit, 2, 2), radius + 1, radius + 1, ring);
            }
            using var halo = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var dot = new SKPaint { Color = red, IsAntialias = true };
            c.DrawCircle(pk, 4.6f / _zoom, halo);
            c.DrawCircle(pk, 3.4f / _zoom, dot);
        }
        c.Restore();
        DrawWalls(c);
    }

    /// <summary>Inner shadow along the closed left/top desk edges (screen space).</summary>
    private void DrawWalls(SKCanvas c)
    {
        const float depth = 10;
        float w = (float)ActualWidth, h = (float)ActualHeight;
        var dark = new SKColor(0, 0, 0, (byte)(Themes.Current.Dark ? 120 : 46));
        if (_pan.X > -depth)
        {
            using var sh = SKShader.CreateLinearGradient(new SKPoint(_pan.X, 0), new SKPoint(_pan.X + depth, 0), new[] { dark, SKColors.Transparent }, SKShaderTileMode.Clamp);
            using var p = new SKPaint { Shader = sh };
            c.DrawRect(SKRect.Create(_pan.X, 0, depth, h), p);
        }
        if (_pan.Y > -depth)
        {
            using var sh = SKShader.CreateLinearGradient(new SKPoint(0, _pan.Y), new SKPoint(0, _pan.Y + depth), new[] { dark, SKColors.Transparent }, SKShaderTileMode.Clamp);
            using var p = new SKPaint { Shader = sh };
            c.DrawRect(SKRect.Create(0, _pan.Y, w, depth), p);
        }
    }

    private void DrawGrid(SKCanvas c, SKRect view)
    {
        // background pattern chosen in Settings (fades out when zoomed far out)
        var kind = Appearance.Grid;
        if (kind == "none" || _zoom < 0.35f) return;
        bool dark = Themes.Current.Dark;
        SKColor Ink(byte a) => dark ? new SKColor(255, 255, 255, a) : new SKColor(0, 0, 0, a);
        const float step = 30;
        float x0 = MathF.Floor(view.Left / step) * step, y0 = MathF.Floor(view.Top / step) * step;
        float hair = 1f / _zoom;
        switch (kind)
        {
            case "lines":
            {
                using var p = new SKPaint { Color = Ink(18), StrokeWidth = hair };
                for (float x = x0; x < view.Right; x += step) c.DrawLine(x, view.Top, x, view.Bottom, p);
                for (float y = y0; y < view.Bottom; y += step) c.DrawLine(view.Left, y, view.Right, y, p);
                break;
            }
            case "graph":
            {
                using var fine = new SKPaint { Color = Ink(12), StrokeWidth = hair };
                using var bold = new SKPaint { Color = Ink(30), StrokeWidth = 1.4f / _zoom };
                const float minor = step / 2;
                // every 10th thin line (5 grid steps) is bold
                for (int k = (int)MathF.Floor(view.Left / minor); k * minor < view.Right; k++)
                    c.DrawLine(k * minor, view.Top, k * minor, view.Bottom, k % 10 == 0 ? bold : fine);
                for (int k = (int)MathF.Floor(view.Top / minor); k * minor < view.Bottom; k++)
                    c.DrawLine(view.Left, k * minor, view.Right, k * minor, k % 10 == 0 ? bold : fine);
                break;
            }
            case "cross":
            {
                using var p = new SKPaint { Color = Ink(34), StrokeWidth = hair, IsAntialias = true };
                float a = 3.5f / _zoom;
                for (float x = x0; x < view.Right; x += step)
                    for (float y = y0; y < view.Bottom; y += step)
                    {
                        c.DrawLine(x - a, y, x + a, y, p);
                        c.DrawLine(x, y - a, x, y + a, p);
                    }
                break;
            }
            case "ruled":
            {
                using var p = new SKPaint { Color = Ink(22), StrokeWidth = hair };
                for (float y = y0; y < view.Bottom; y += step) c.DrawLine(view.Left, y, view.Right, y, p);
                using var margin = new SKPaint { Color = new SKColor(220, 80, 80, (byte)(dark ? 60 : 50)), StrokeWidth = 1.4f / _zoom };
                if (view.Left < 60 && view.Right > 60) c.DrawLine(60, view.Top, 60, view.Bottom, margin);
                break;
            }
            default:
            {
                using var p = new SKPaint { Color = Ink((byte)(dark ? 26 : 22)), IsAntialias = true };
                float r = 1.1f / _zoom;
                for (float x = x0; x < view.Right; x += step)
                    for (float y = y0; y < view.Bottom; y += step)
                        c.DrawCircle(x, y, r, p);
                break;
            }
        }
    }

    /// <summary>Desk units per PDF point: an A4 portrait page fills the card slot.</summary>
    private const float PaperScale = (CardH - LabelH - 8) / 842f;
    /// <summary>Largest paper shown at true scale (A3's long side); bigger drawings are drawn A3-sized.</summary>
    private const double MaxPaperSide = 1191;

    /// <summary>
    /// The paper of a card, drawn at its real size relative to the others (A4 is half of A3), sitting
    /// on the name label. The size comes from the first page (a binder's cover); the page shown is
    /// fitted into that sheet.
    /// </summary>
    private SKRect FitPage(DeskDocument d, SKRect area)
    {
        var shown = Shown(d);
        var basis = d.Cover ?? shown;
        var (bw, bh) = basis is null ? (595.0, 842.0) : basis.DisplaySize;
        double k = Math.Min(1, MaxPaperSide / Math.Max(1, Math.Max(bw, bh))) * PaperScale;
        double boxW = bw * k, boxH = bh * k;
        var (w, h) = shown is null ? (bw, bh) : shown.DisplaySize;
        float s = (float)Math.Min(boxW / Math.Max(1, w), boxH / Math.Max(1, h));
        float fw = (float)w * s, fh = (float)h * s;
        return SKRect.Create(area.MidX - fw / 2, area.Bottom - fh - 2, fw, fh);
    }

    private static string Ellipsize(string s, SKFont f, float max)
    {
        if (f.MeasureText(s) <= max) return s;
        for (int n = s.Length - 1; n > 0; n--)
        {
            var t = s[..n] + "…";
            if (f.MeasureText(t) <= max) return t;
        }
        return "…";
    }

    // ------------------------------------------------------------------ input

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            // Ctrl+wheel = zoom (one notch ≈ 12%; smooth for high-resolution wheels) around the
            // selected document when one is selected and visible, otherwise around the cursor.
            ZoomBy(MathF.Pow(1.12f, e.Delta / 120f), SelectionAnchor() ?? e.GetPosition(this));
        }
        else
        {
            // Wheel alone scrolls the desk (Shift+wheel: sideways); it never zooms.
            float step = e.Delta / 120f * 60f;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) _pan.X += step; else _pan.Y += step;
            ClampPan();
            InvalidateVisual();
        }
        UpdatePick(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        Focus();
        _down = e.GetPosition(this);
        _downWorld = ToWorld(_down);
        if (e.ChangedButton == MouseButton.Middle && e.ClickCount == 2)
        {
            // double-click with the wheel button: show the whole desk
            ZoomToFit();
            return;
        }
        if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && _spaceDown))
        {
            _drag = Drag.Pan;
            Cursor = Cursors.SizeAll;
            CaptureMouse();
            return;
        }
        var hit = HitTest(_downWorld);
        if (e.ChangedButton == MouseButton.Right)
        {
            if (hit is not null && !_selected.Contains(hit.Id)) Select(new[] { hit.Id });
            ContextRequested?.Invoke(hit, _down);
            return;
        }
        if (e.ChangedButton != MouseButton.Left) return;
        if (hit is not null && hit.PageCount > 1 && _zoom > 0.25f)
        {
            var r = CardRect(hit);
            var (_, prev, next, _) = Pager(FitPage(hit, new SKRect(r.Left, r.Top, r.Right, r.Bottom - LabelH)), ShownPage(hit.Id), hit.PageCount);
            if (prev.Contains(_downWorld) || next.Contains(_downWorld))
            {
                ShowPage(hit.Id, ShownPage(hit.Id) + (next.Contains(_downWorld) ? 1 : -1));
                return;
            }
        }
        if (e.ClickCount == 2 && hit is not null && !ReadOnly && LabelRect(hit.Id) is { } lr && lr.Contains(_down))
        {
            // double-click on the name: rename in place
            Select(new[] { hit.Id });
            RenameRequested?.Invoke(hit, lr);
            return;
        }
        if (e.ClickCount == 2 && hit is not null)
        {
            OpenRequested?.Invoke(hit);
            return;
        }
        var mods = Keyboard.Modifiers;
        if (hit is null)
        {
            if (!mods.HasFlag(ModifierKeys.Control) && !mods.HasFlag(ModifierKeys.Shift)) _selected.Clear();
            _drag = Drag.Band;
            _band = new SKRect(_downWorld.X, _downWorld.Y, _downWorld.X, _downWorld.Y);
        }
        else
        {
            _ctrlToggle = null;
            _ctrlAtDown = mods.HasFlag(ModifierKeys.Control) && !ReadOnly;
            if (mods.HasFlag(ModifierKeys.Control))
            {
                // Ctrl+click toggles (decided on mouse-up); Ctrl+drag copies the selection.
                if (_selected.Contains(hit.Id)) _ctrlToggle = hit.Id;
                else _selected.Add(hit.Id);
            }
            else if (mods.HasFlag(ModifierKeys.Shift)) _selected.Add(hit.Id);
            else if (!_selected.Contains(hit.Id))
            {
                _selected.Clear();
                _selected.Add(hit.Id);
            }
            _drag = _selected.Contains(hit.Id) && !ReadOnly ? Drag.Move : Drag.None;
            _moveDelta = SKPoint.Empty;
            _moved = false;
            _bindTarget = null;
        }
        SelectionChanged?.Invoke();
        CaptureMouse();
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_drag == Drag.None)
        {
            UpdatePick(p);
            return;
        }
        switch (_drag)
        {
            case Drag.Pan:
                if (_spaceDown) _spacePanned = true;
                _pan.X += (float)(p.X - _down.X);
                _pan.Y += (float)(p.Y - _down.Y);
                _down = p;
                ClampPan();
                break;
            case Drag.Move:
            {
                // Leaving the desk area turns the move into an OLE drag (copy files out).
                if (p.X < -4 || p.Y < -4 || p.X > ActualWidth + 4 || p.Y > ActualHeight + 4)
                {
                    var ids = _selected.ToList();
                    _drag = Drag.None;
                    _moveDelta = SKPoint.Empty;
                    ReleaseMouseCapture();
                    InvalidateVisual();
                    DragOutRequested?.Invoke(ids);
                    return;
                }
                var w = ToWorld(p);
                // Cards stop at the closed left/top edges.
                var sel = _docs.Where(d => _selected.Contains(d.Id)).ToList();
                float minX = sel.Count > 0 ? (float)sel.Min(d => d.X) : 0, minY = sel.Count > 0 ? (float)sel.Min(d => d.Y) : 0;
                _moveDelta = new SKPoint(Math.Max(w.X - _downWorld.X, -minX), Math.Max(w.Y - _downWorld.Y, -minY));
                if (Math.Abs(p.X - _down.X) > 3 || Math.Abs(p.Y - _down.Y) > 3) _moved = true;
                // The card under the cursor would receive the dragged cards (not when copying).
                _bindTarget = _moved && !Copying ? HitTest(w, skipSelected: true)?.Id : null;
                break;
            }
            case Drag.Band:
                var b = ToWorld(p);
                _band = new SKRect(_downWorld.X, _downWorld.Y, b.X, b.Y);
                var sr = _band.Standardized;
                if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) _selected.Clear();
                foreach (var d in _docs)
                    if (sr.IntersectsWith(SKRect.Create((float)d.X, (float)d.Y, CardW, CardH))) _selected.Add(d.Id);
                break;
        }
        InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        var drag = _drag;
        _drag = Drag.None;
        ReleaseMouseCapture();
        if (drag == Drag.Pan) Cursor = _spaceDown ? Cursors.Hand : Cursors.Arrow;
        bool copy = drag == Drag.Move && _moved && CtrlCopy;
        _ctrlAtDown = false;
        _bindTarget = null;
        if (drag == Drag.Move && !_moved && _ctrlToggle is { } toggle)
        {
            _selected.Remove(toggle);
            SelectionChanged?.Invoke();
        }
        _ctrlToggle = null;
        if (copy)
        {
            var items = _docs.Where(d => _selected.Contains(d.Id))
                .Select(d => (d.Id, Math.Max(0, d.X + _moveDelta.X), Math.Max(0, d.Y + _moveDelta.Y))).ToList();
            _moved = false;
            _moveDelta = SKPoint.Empty;
            InvalidateVisual();
            CopyRequested?.Invoke(items);
            return;
        }
        if (drag == Drag.Move && _moved && (Math.Abs(_moveDelta.X) > 2 || Math.Abs(_moveDelta.Y) > 2))
        {
            var target = HitTest(ToWorld(e.GetPosition(this)), skipSelected: true);
            if (target is not null)
            {
                BindRequested?.Invoke(_selected.ToList(), target.Id);
            }
            else
            {
                var moves = _docs.Where(d => _selected.Contains(d.Id))
                    .Select(d => (d.Id, d.X + _moveDelta.X, d.Y + _moveDelta.Y)).ToList();
                foreach (var d in _docs.Where(d => _selected.Contains(d.Id)))
                {
                    d.X += _moveDelta.X;
                    d.Y += _moveDelta.Y;
                }
                MoveCommitted?.Invoke(moves);
            }
        }
        if (drag == Drag.Band) SelectionChanged?.Invoke();
        _moveDelta = SKPoint.Empty;
        _moved = false;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Space && !e.IsRepeat) { _spaceDown = true; _spacePanned = false; Cursor = Cursors.Hand; }
        if ((e.Key is Key.LeftCtrl or Key.RightCtrl) && _drag == Drag.Move) RefreshDragTarget();
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            _spaceDown = false;
            Cursor = Cursors.Arrow;
            if (!_spacePanned) SpaceTapped?.Invoke(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        }
        if ((e.Key is Key.LeftCtrl or Key.RightCtrl) && _drag == Drag.Move) RefreshDragTarget();
        base.OnKeyUp(e);
    }

    private void RefreshDragTarget()
    {
        _bindTarget = _moved && !Copying ? HitTest(ToWorld(Mouse.GetPosition(this)), skipSelected: true)?.Id : null;
        InvalidateVisual();
    }

    private bool IsOwnDrag(DragEventArgs e) => e.Data.GetDataPresent("FastDesk.Cards");

    protected override void OnDragOver(DragEventArgs e)
    {
        if (ReadOnly) { e.Effects = DragDropEffects.None; e.Handled = true; return; }
        bool files = e.Data.GetDataPresent(DataFormats.FileDrop) && !IsOwnDrag(e);
        e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
        var target = files ? HitTest(ToWorld(e.GetPosition(this))) : null;
        long? t = target is { IsBinder: true } ? target.Id : null;
        if (t != _dropTarget)
        {
            _dropTarget = t;
            InvalidateVisual();
        }
        e.Handled = true;
    }

    protected override void OnDragLeave(DragEventArgs e)
    {
        if (_dropTarget is not null)
        {
            _dropTarget = null;
            InvalidateVisual();
        }
    }

    protected override void OnDrop(DragEventArgs e)
    {
        var target = _dropTarget;
        _dropTarget = null;
        InvalidateVisual();
        // Our own cards dragged back in: nothing to import.
        if (IsOwnDrag(e)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            FilesDropped?.Invoke(files, ToWorld(e.GetPosition(this)), target);
    }
}
