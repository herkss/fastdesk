using System.Text.Json;
using FastDesk.Core;
using FastDesk.UI.Services;
using SkiaSharp;

namespace FastDesk.UI.Controls;

/// <summary>
/// Options of one annotation tool (or of one existing annotation while it is being edited).
/// Colours are "#rrggbb"; opacity is kept separately and folded into the alpha channel of the
/// stored annotation colour, which the core and the PDF export already honour.
/// </summary>
public sealed class ToolStyle
{
    /// <summary>Main colour: line / marker / stamp / post-it background / text colour.</summary>
    public string Color { get; set; } = "#e53935";
    public double Opacity { get; set; } = 1;
    /// <summary>Fill or background colour; null = none.</summary>
    public string? Fill { get; set; }
    public double FillOpacity { get; set; } = 1;
    /// <summary>Outline of post-its and text boxes; null = default (post-it) / none (text), "none" = hidden.</summary>
    public string? Border { get; set; }
    public double Width { get; set; } = 2;
    /// <summary>solid | dash | dot</summary>
    public string Dash { get; set; } = "solid";
    public double Radius { get; set; }
    /// <summary>Post-it outline: square | rounded | folded</summary>
    public string Shape { get; set; } = "square";
    public string TextColor { get; set; } = "#212121";
    public double FontSize { get; set; } = 12;
    public double BoxW { get; set; } = 150;
    /// <summary>Text: font family (installed on this PC); empty = the standard font.</summary>
    public string Font { get; set; } = "";
    /// <summary>Stamps: turn in degrees clockwise (new stamps are placed turned this much).</summary>
    public double Angle { get; set; }
    public double BoxH { get; set; } = 100;
    public bool ArrowStart { get; set; }
    public bool ArrowEnd { get; set; }
    /// <summary>Highlighter: always draw straight lines (otherwise Shift).</summary>
    public bool Straight { get; set; }
    public string StampStyle { get; set; } = "approved";
    public string StampText { get; set; } = "";
    public bool StampDate { get; set; } = true;
    public double Scale { get; set; } = 1;

    public ToolStyle Clone() => (ToolStyle)MemberwiseClone();

    public static string Hex(string rgb, double opacity)
    {
        var c = Paint.Color(rgb, SKColors.Black);
        return Paint.Hex(c.WithAlpha((byte)Math.Round(Math.Clamp(opacity, 0, 1) * 255)));
    }

    public static (string Rgb, double Opacity) Split(string? hex, string fallback)
    {
        var c = Paint.Color(hex, Paint.Color(fallback, SKColors.Black));
        return ($"#{c.Red:x2}{c.Green:x2}{c.Blue:x2}", c.Alpha / 255.0);
    }

    public string MainHex => Hex(Color, Opacity);
    public string? FillHex => Fill is null ? null : Hex(Fill, FillOpacity);
    public string? BorderHex => Border switch { null => null, "none" => "#00000000", var b => Hex(b, 1) };
    public string? DashValue => Dash == "solid" ? null : Dash;

    // ------------------------------------------------------------------ defaults per tool

    public static ToolStyle DefaultFor(Tool t) => t switch
    {
        Tool.Sticky => new() { Color = "#fff176", TextColor = "#212121", FontSize = 9, BoxW = 150, BoxH = 100 },
        Tool.Highlight => new() { Color = "#ffeb3b", Opacity = 0.5, Width = 12 },
        Tool.Text => new() { Color = "#1d1d1f", FontSize = 12, FillOpacity = 1 },
        Tool.Rect => new() { Color = "#e53935", Width = 2, FillOpacity = 0.25 },
        Tool.Ellipse => new() { Color = "#e53935", Width = 2, FillOpacity = 0.25 },
        Tool.Line => new() { Color = "#e53935", Width = 2 },
        Tool.Arrow => new() { Color = "#e53935", Width = 2, ArrowEnd = true },
        Tool.Stamp => new() { Color = "#e53935", StampStyle = "approved", StampDate = true },
        Tool.ImageStamp => new() { BoxW = 100 },
        Tool.Mask => new() { Color = "#ffffff" },
        _ => new(),
    };

    /// <summary>Tool styles remembered between sessions (desk setting "viewer.tools").</summary>
    public static Dictionary<Tool, ToolStyle> Load(FastDeskCore core)
    {
        var d = Enum.GetValues<Tool>().ToDictionary(t => t, DefaultFor);
        try
        {
            if (core.Call<string?>("settings.get", new { key = "viewer.tools" }) is { Length: > 0 } json
                && JsonSerializer.Deserialize<Dictionary<string, ToolStyle>>(json) is { } saved)
                foreach (var (k, v) in saved)
                    if (Enum.TryParse<Tool>(k, out var t)) d[t] = v;
        }
        catch (Exception) { }
        return d;
    }

    public static void Save(FastDeskCore core, Dictionary<Tool, ToolStyle> styles)
    {
        try
        {
            var json = JsonSerializer.Serialize(styles.ToDictionary(k => k.Key.ToString(), v => v.Value));
            core.Do("settings.set", new { key = "viewer.tools", value = json });
        }
        catch (Exception) { }
    }

    // ------------------------------------------------------------------ annotation ⇄ style

    /// <summary>An angle folded into -180 … 180.</summary>
    public static double NormAngle(double a)
    {
        a %= 360;
        if (a > 180) a -= 360;
        if (a <= -180) a += 360;
        return Math.Round(a, 1);
    }

    /// <summary>The tool whose option panel edits an annotation of this kind.</summary>
    public static Tool ToolFor(Annotation a) => a.Kind switch
    {
        "sticky" => Tool.Sticky,
        "highlight" => Tool.Highlight,
        "text" => Tool.Text,
        "rect" => Tool.Rect,
        "ellipse" => Tool.Ellipse,
        "line" => a.ArrowEnd == true || a.ArrowStart == true ? Tool.Arrow : Tool.Line,
        "stamp" => a.Style == "image" ? Tool.ImageStamp : Tool.Stamp,
        "mask" => Tool.Mask,
        _ => Tool.Select,
    };

    public static ToolStyle FromAnnotation(Annotation a)
    {
        var s = DefaultFor(ToolFor(a));
        switch (a.Kind)
        {
            case "sticky":
                (s.Color, s.Opacity) = Split(a.Color, "#fff176");
                s.TextColor = Split(a.TextColor, "#212121").Rgb;
                s.FontSize = a.Size ?? 9;
                s.Shape = a.Shape ?? "square";
                s.Border = a.Border is null ? null : Split(a.Border, "#9e9d24").Opacity == 0 ? "none" : Split(a.Border, "#9e9d24").Rgb;
                s.Angle = a.Angle ?? 0;
                break;
            case "highlight":
                (s.Color, s.Opacity) = Split(a.Color, "#ffeb3b");
                s.Width = a.Width ?? 12;
                break;
            case "text":
                (s.Color, s.Opacity) = Split(a.Color, "#1d1d1f");
                s.FontSize = a.Size ?? 12;
                s.Font = a.Font ?? "";
                s.Angle = a.Angle ?? 0;
                if (a.Background is { } bg) (s.Fill, s.FillOpacity) = Split(bg, "#ffffff");
                s.Border = a.Border is null || Split(a.Border, "#000000").Opacity == 0 ? null : Split(a.Border, "#000000").Rgb;
                break;
            case "rect":
            case "ellipse":
            case "line":
                (s.Color, s.Opacity) = Split(a.Stroke, "#e53935");
                s.Width = a.Width ?? 2;
                s.Dash = a.Dash ?? "solid";
                s.Radius = a.Radius ?? 0;
                if (a.Fill is { } f) (s.Fill, s.FillOpacity) = Split(f, "#ffffff");
                s.ArrowStart = a.ArrowStart == true;
                s.ArrowEnd = a.ArrowEnd == true;
                break;
            case "stamp":
                (s.Color, s.Opacity) = Split(a.Color, "#e53935");
                s.StampStyle = a.Style ?? "approved";
                s.StampText = a.Text ?? "";
                s.StampDate = a.Date is not null;
                if (a.Style == "image" && a.W is { } iw) s.BoxW = iw;
                s.Angle = a.Angle ?? 0;
                break;
            case "mask":
                s.Color = Split(a.Color, "#ffffff").Rgb;
                break;
        }
        return s;
    }

    /// <summary>Copy of the annotation with this style applied (geometry and text unchanged).</summary>
    public Annotation ApplyTo(Annotation a)
    {
        var u = a.ToPayload();
        u.Id = a.Id;
        switch (a.Kind)
        {
            case "sticky":
                u.Color = MainHex;
                u.TextColor = Hex(TextColor, 1);
                u.Size = FontSize;
                u.Shape = Shape == "square" ? null : Shape;
                u.Border = BorderHex;
                u.Angle = NormAngle(Angle) is var pa && pa != 0 ? pa : null;
                break;
            case "highlight":
                u.Color = MainHex;
                u.Width = Width;
                break;
            case "text":
                u.Color = MainHex;
                u.Size = FontSize;
                u.Font = string.IsNullOrEmpty(Font) ? null : Font;
                u.Angle = NormAngle(Angle) is var ta && ta != 0 ? ta : null;
                u.Background = FillHex;
                u.Border = Border is null or "none" ? null : Hex(Border, 1);
                break;
            case "rect":
            case "ellipse":
                u.Stroke = MainHex;
                u.Width = Width;
                u.Dash = DashValue;
                u.Fill = FillHex;
                u.Radius = a.Kind == "rect" && Radius > 0 ? Radius : null;
                break;
            case "line":
                u.Stroke = MainHex;
                u.Width = Width;
                u.Dash = DashValue;
                u.ArrowStart = ArrowStart;
                u.ArrowEnd = ArrowEnd;
                break;
            case "stamp":
                u.Color = MainHex;
                u.Angle = NormAngle(Angle) is var ang && ang != 0 ? ang : null;
                if (a.Style != "image")
                {
                    u.Style = StampStyle;
                    u.Text = StampStyle == "custom" ? StampText : "";
                    u.Date = StampDate ? (a.Date ?? DateTime.Now.ToString("yyyy-MM-dd")) : null;
                }
                else if (a.W is { } w0 && a.H is { } h0 && w0 > 0 && Math.Abs(BoxW - w0) > 0.5)
                {
                    // a picture (stamp or pasted region) keeps its shape around its centre
                    double w1 = BoxW, h1 = h0 * BoxW / w0;
                    u.X = (a.X ?? 0) + (w0 - w1) / 2;
                    u.Y = (a.Y ?? 0) + (h0 - h1) / 2;
                    u.W = w1;
                    u.H = h1;
                }
                break;
            case "mask":
                u.Color = Hex(Color, 1);
                break;
        }
        return u;
    }
}
