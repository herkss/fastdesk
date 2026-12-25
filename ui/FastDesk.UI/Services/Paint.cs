using FastDesk.Core;
using SkiaSharp;

namespace FastDesk.UI.Services;

/// <summary>Skia drawing helpers shared by the desk and the viewer.</summary>
public static class Paint
{
    private static SKTypeface? _cjk;

    /// <summary>Typeface able to render Hangul/Kana/Han (falls back to the default).</summary>
    public static SKTypeface Cjk => _cjk ??=
        SKFontManager.Default.MatchCharacter('가') ?? SKFontManager.Default.MatchCharacter('あ') ?? SKTypeface.Default;

    private static readonly Dictionary<string, SKTypeface?> _families = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The chosen font for text (installed family), else the usual one for the characters.</summary>
    public static SKTypeface For(string text, string? family)
    {
        if (!string.IsNullOrEmpty(family))
        {
            if (!_families.TryGetValue(family, out var tf))
                // a Korean name (맑은 고딕) comes back under its English family name; an unknown name
                // comes back as the default face → treated as not installed
                _families[family] = tf = SKTypeface.FromFamilyName(family) is { } t
                    && (string.Equals(t.FamilyName, family, StringComparison.OrdinalIgnoreCase) || t.FamilyName != SKTypeface.Default.FamilyName) ? t : null;
            // a Latin-only font cannot draw Hangul / Kana: keep the CJK face for such text
            if (tf is not null && text.All(ch => ch < 0x1100 || tf.ContainsGlyph(ch))) return tf;
        }
        return For(text);
    }

    public static SKTypeface For(string text)
    {
        foreach (var ch in text)
            if (ch >= 0x1100) return Cjk;
        return SKTypeface.Default;
    }

    public static SKColor Color(string? hex, SKColor fallback)
    {
        if (string.IsNullOrEmpty(hex)) return fallback;
        var h = hex.TrimStart('#');
        try
        {
            byte P(int i) => Convert.ToByte(h.Substring(i, 2), 16);
            return h.Length switch
            {
                6 => new SKColor(P(0), P(2), P(4)),
                8 => new SKColor(P(0), P(2), P(4), P(6)),
                _ => fallback,
            };
        }
        catch { return fallback; }
    }

    public static string Hex(SKColor c) => $"#{c.Red:x2}{c.Green:x2}{c.Blue:x2}{c.Alpha:x2}";

    /// <summary>Greedy wrap by measured width; honours explicit newlines.</summary>
    public static List<string> Wrap(string text, SKFont font, float maxWidth)
    {
        var lines = new List<string>();
        foreach (var para in text.Replace("\r", "").Split('\n'))
        {
            var cur = "";
            foreach (var ch in para)
            {
                var next = cur + ch;
                if (cur.Length > 0 && font.MeasureText(next) > maxWidth)
                {
                    int sp = cur.LastIndexOf(' ');
                    if (sp > 0)
                    {
                        lines.Add(cur[..sp]);
                        cur = cur[(sp + 1)..] + ch;
                    }
                    else
                    {
                        lines.Add(cur);
                        cur = ch.ToString();
                    }
                }
                else cur = next;
            }
            lines.Add(cur);
        }
        return lines;
    }

    public static void TextBlock(SKCanvas c, string text, SKRect r, float size, SKColor color, float pad, string? family = null)
    {
        using var font = new SKFont(For(text, family), size);
        using var p = new SKPaint { Color = color, IsAntialias = true };
        float lh = size * 1.25f;
        int i = 0;
        foreach (var line in Wrap(text, font, Math.Max(size, r.Width - 2 * pad)))
        {
            float baseline = r.Top + pad + size * 0.88f + i++ * lh;
            if (baseline > r.Bottom + size * 0.2f) break;
            c.DrawText(line, r.Left + pad, baseline, SKTextAlign.Left, font, p);
        }
    }

    public static string StampLabel(string? style, string? text) =>
        !string.IsNullOrEmpty(text) ? text! : style switch
        {
            "approved" => "APPROVED",
            "rejected" => "REJECTED",
            "received" => "RECEIVED",
            "confidential" => "CONFIDENTIAL",
            _ => "",
        };

    /// <summary>Draw annotations in page source-display space (points, y down). Mirrors core pdf_engine.</summary>
    public static void Annotations(SKCanvas c, IEnumerable<Annotation> anns, Func<string, SKImage?>? stampImage = null, long? selected = null)
    {
        foreach (var a in anns)
        {
            Annotation(c, a, stampImage);
            if (selected == a.Id)
            {
                var (x, y, w, h) = a.Bounds();
                using var sel = new SKPaint { Color = new SKColor(0x19, 0x76, 0xd2), IsStroke = true, StrokeWidth = 1.2f, PathEffect = SKPathEffect.CreateDash(new[] { 4f, 3f }, 0), IsAntialias = true };
                c.Save();
                if (a.Angle is double sa && sa != 0) c.RotateDegrees((float)sa, (float)(x + w / 2), (float)(y + h / 2));
                c.DrawRect(new SKRect((float)x - 2, (float)y - 2, (float)(x + w) + 2, (float)(y + h) + 2), sel);
                c.Restore();
            }
        }
    }

    public static void Annotation(SKCanvas c, Annotation a, Func<string, SKImage?>? stampImage = null)
    {
        // a turned stamp / text / post-it: drawn upright inside a turned canvas, about its centre
        if (a.Kind is "stamp" or "text" or "sticky" && a.Angle is double ang && ang != 0)
        {
            c.Save();
            c.RotateDegrees((float)ang, (float)((a.X ?? 0) + (a.W ?? 0) / 2), (float)((a.Y ?? 0) + (a.H ?? 0) / 2));
            var upright = a.ToPayload();
            upright.Angle = null;
            Annotation(c, upright, stampImage);
            c.Restore();
            return;
        }
        SKRect R() => SKRect.Create((float)(a.X ?? 0), (float)(a.Y ?? 0), (float)(a.W ?? 0), (float)(a.H ?? 0));
        switch (a.Kind)
        {
            case "mask":
            {
                using var p = new SKPaint { Color = Color(a.Color, SKColors.White), Style = SKPaintStyle.Fill };
                c.DrawRect(R(), p);
                break;
            }
            case "rect":
            case "ellipse":
            {
                var r = R();
                float rad = a.Kind == "rect" ? (float)Math.Min(a.Radius ?? 0, Math.Min(r.Width, r.Height) / 2) : 0;
                void Shape(SKPaint p)
                {
                    if (a.Kind == "ellipse") c.DrawOval(r, p);
                    else if (rad > 0) c.DrawRoundRect(r, rad, rad, p);
                    else c.DrawRect(r, p);
                }
                if (a.Fill is { } f)
                {
                    using var fp = new SKPaint { Color = Color(f, SKColors.Transparent), IsAntialias = true };
                    Shape(fp);
                }
                float w = (float)(a.Width ?? 2);
                if (w > 0)
                {
                    using var sp = new SKPaint { Color = Color(a.Stroke, SKColors.Red), IsStroke = true, StrokeWidth = w, IsAntialias = true, PathEffect = DashEffect(a.Dash, w) };
                    Shape(sp);
                }
                break;
            }
            case "line":
            {
                var col = Color(a.Stroke, SKColors.Red);
                float w = (float)(a.Width ?? 2);
                var p1 = new SKPoint((float)(a.X1 ?? 0), (float)(a.Y1 ?? 0));
                var p2 = new SKPoint((float)(a.X2 ?? 0), (float)(a.Y2 ?? 0));
                using var sp = new SKPaint { Color = col, IsStroke = true, StrokeWidth = w, StrokeCap = SKStrokeCap.Round, IsAntialias = true, PathEffect = DashEffect(a.Dash, w) };
                c.DrawLine(p1, p2, sp);
                using var fp = new SKPaint { Color = col, IsAntialias = true };
                if (a.ArrowEnd == true) c.DrawPath(ArrowHead(p2, p1, w), fp);
                if (a.ArrowStart == true) c.DrawPath(ArrowHead(p1, p2, w), fp);
                break;
            }
            case "highlight":
            {
                if (a.Points is not { Count: > 0 }) break;
                using var path = new SKPath();
                path.MoveTo((float)a.Points[0][0], (float)a.Points[0][1]);
                foreach (var q in a.Points.Skip(1)) path.LineTo((float)q[0], (float)q[1]);
                using var p = new SKPaint
                {
                    Color = Color(a.Color, new SKColor(0xff, 0xeb, 0x3b, 0x80)), IsStroke = true, StrokeWidth = (float)(a.Width ?? 12),
                    StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, BlendMode = SKBlendMode.Multiply, IsAntialias = true,
                };
                c.DrawPath(path, p);
                break;
            }
            case "sticky":
            {
                bool collapsed = a.Collapsed == true;
                var r = collapsed ? SKRect.Create((float)(a.X ?? 0), (float)(a.Y ?? 0), 18, 18) : R();
                using var fp = new SKPaint { Color = Color(a.Color, new SKColor(0xff, 0xf1, 0x76)), IsAntialias = true };
                using var sp = new SKPaint { Color = Color(a.Border, new SKColor(0x9e, 0x9d, 0x24)), IsStroke = true, StrokeWidth = 0.5f, IsAntialias = true };
                using var outline = collapsed ? Rect(r) : StickyPath(r, a.Shape);
                c.DrawPath(outline, fp);
                c.DrawPath(outline, sp);
                if (!collapsed) TextBlock(c, a.Text ?? "", r, (float)(a.Size ?? 9), Color(a.TextColor, new SKColor(0x21, 0x21, 0x21)), 4);
                break;
            }
            case "text":
            {
                var r = R();
                if (a.Background is { } bg)
                {
                    using var bp = new SKPaint { Color = Color(bg, SKColors.Transparent) };
                    c.DrawRect(r, bp);
                }
                if (a.Border is { } bd)
                {
                    using var bp = new SKPaint { Color = Color(bd, SKColors.Transparent), IsStroke = true, StrokeWidth = 0.8f, IsAntialias = true };
                    c.DrawRect(r, bp);
                }
                TextBlock(c, a.Text ?? "", r, (float)(a.Size ?? 12), Color(a.Color, SKColors.Black), 2, a.Font);
                break;
            }
            case "stamp":
            {
                var r = R();
                if (a.Style == "image")
                {
                    if (a.ImageBlob is { } b && stampImage?.Invoke(b) is { } img)
                    {
                        // 투명도: the alpha of the picture's colour
                        byte alpha = Color(a.Color, SKColors.Black).Alpha;
                        using var ip = alpha < 255 ? new SKPaint { Color = SKColors.White.WithAlpha(alpha) } : null;
                        c.DrawImage(img, r, new SKSamplingOptions(SKFilterMode.Linear), ip);
                    }
                    break;
                }
                var col = Color(a.Color, SKColors.Red);
                using var sp = new SKPaint { Color = col, IsStroke = true, StrokeWidth = 1.5f, IsAntialias = true };
                c.DrawRect(r, sp);
                c.DrawRect(SKRect.Inflate(r, -3, -3), sp);
                var lines = new[] { StampLabel(a.Style, a.Text), a.Date ?? "" }.Where(s => s.Length > 0).ToArray();
                if (lines.Length == 0) break;
                using var probe = new SKFont(For(string.Concat(lines)), 1);
                float widest = lines.Max(l => probe.MeasureText(l));
                float size = Math.Min(r.Height * 0.8f / (lines.Length * 1.2f), r.Width * 0.9f / Math.Max(0.1f, widest));
                using var font = new SKFont(For(string.Concat(lines)), size);
                using var tp = new SKPaint { Color = col, IsAntialias = true };
                float total = lines.Length * size * 1.2f;
                for (int i = 0; i < lines.Length; i++)
                {
                    float baseline = r.Top + (r.Height - total) / 2 + size * (0.95f + 1.2f * i);
                    c.DrawText(lines[i], r.MidX, baseline, SKTextAlign.Center, font, tp);
                }
                break;
            }
        }
    }

    /// <summary>Dash pattern matching core pdf_engine (multiples of the line width).</summary>
    public static SKPathEffect? DashEffect(string? dash, float width)
    {
        float w = Math.Max(0.5f, width);
        return dash switch
        {
            "dash" => SKPathEffect.CreateDash(new[] { w * 4f, w * 2.5f }, 0),
            "dot" => SKPathEffect.CreateDash(new[] { 0.01f, w * 2f }, 0),
            _ => null,
        };
    }

    private static SKPath Rect(SKRect r)
    {
        var p = new SKPath();
        p.AddRect(r);
        return p;
    }

    /// <summary>Post-it outline: square (default), rounded, folded (dog-ear bottom-right).</summary>
    public static SKPath StickyPath(SKRect r, string? shape)
    {
        var p = new SKPath();
        switch (shape)
        {
            case "rounded":
            {
                float k = Math.Min(r.Width, r.Height) * 0.12f;
                p.AddRoundRect(r, k, k);
                break;
            }
            case "folded":
            {
                float f = Math.Min(Math.Min(r.Width, r.Height) * 0.2f, 18);
                p.MoveTo(r.Left, r.Top);
                p.LineTo(r.Right, r.Top);
                p.LineTo(r.Right, r.Bottom - f);
                p.LineTo(r.Right - f, r.Bottom);
                p.LineTo(r.Left, r.Bottom);
                p.Close();
                break;
            }
            default:
                p.AddRect(r);
                break;
        }
        return p;
    }

    private static SKPath ArrowHead(SKPoint tip, SKPoint from, float width)
    {
        float dx = tip.X - from.X, dy = tip.Y - from.Y;
        float len = MathF.Max(1e-3f, MathF.Sqrt(dx * dx + dy * dy));
        float ux = dx / len, uy = dy / len;
        float l = MathF.Max(8, width * 4), hw = l * 0.45f;
        var b = new SKPoint(tip.X - ux * l, tip.Y - uy * l);
        var path = new SKPath();
        path.MoveTo(tip);
        path.LineTo(b.X - uy * hw, b.Y + ux * hw);
        path.LineTo(b.X + uy * hw, b.Y - ux * hw);
        path.Close();
        return path;
    }

    /// <summary>
    /// Matrix mapping page source-display space (points) to the final view (after crop + user
    /// rotation), scaled by <paramref name="zoom"/>. Returns the final displayed size too.
    /// </summary>
    public static (SKMatrix M, float W, float H) PageMatrix(Page p, float zoom)
    {
        float cx = 0, cy = 0, cw = (float)p.Width, ch = (float)p.Height;
        if (p.Crop is { } c) { cx = (float)c.X; cy = (float)c.Y; cw = (float)c.W; ch = (float)c.H; }
        var m = SKMatrix.CreateTranslation(-cx, -cy);
        SKMatrix rot = (((p.Rotation % 360) + 360) % 360) switch
        {
            90 => new SKMatrix(0, -1, ch, 1, 0, 0, 0, 0, 1),
            180 => new SKMatrix(-1, 0, cw, 0, -1, ch, 0, 0, 1),
            270 => new SKMatrix(0, 1, 0, -1, 0, cw, 0, 0, 1),
            _ => SKMatrix.Identity,
        };
        m = m.PostConcat(rot).PostConcat(SKMatrix.CreateScale(zoom, zoom));
        bool swap = p.Rotation % 180 != 0;
        return (m, (swap ? ch : cw) * zoom, (swap ? cw : ch) * zoom);
    }
}
