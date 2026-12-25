using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using FastDesk.UI.Services;

namespace FastDesk.UI.Controls;

/// <summary>
/// Colour choice shown as colour, not as words: a round swatch button that opens a palette of
/// 90 colours (greys, vivid, tints, shades, post-it pastels), the recently used colours and a
/// #hex field. Optionally offers "none" (no fill / no outline).
/// </summary>
public sealed class ColorSwatch : Button
{
    private static readonly List<string> Recent = new();

    public static readonly string[] Quick =
    {
        "#1d1d1f", "#e53935", "#ff9500", "#ffcc00", "#34c759", "#00c7be", "#0a84ff", "#5856d6", "#af52de", "#ff2d55", "#ffffff",
    };

    private static readonly string[] Greys = { "#000000", "#262626", "#434343", "#666666", "#999999", "#b7b7b7", "#cccccc", "#d9d9d9", "#efefef", "#ffffff" };
    private static readonly string[] Vivid = { "#e53935", "#ff9500", "#ffcc00", "#34c759", "#00c7be", "#30b0ff", "#0a84ff", "#5856d6", "#af52de", "#ff2d55" };
    private static readonly string[] Pastel = { "#fff176", "#ffe082", "#ffcc80", "#ffab91", "#f8bbd0", "#e1bee7", "#c5cae9", "#b3e5fc", "#b2dfdb", "#c5e1a5" };

    public static IEnumerable<string[]> Rows()
    {
        yield return Greys;
        foreach (var t in new[] { 0.8, 0.6, 0.4 }) yield return Vivid.Select(c => Mix(c, "#ffffff", t)).ToArray();
        yield return Vivid;
        foreach (var t in new[] { 0.25, 0.5 }) yield return Vivid.Select(c => Mix(c, "#000000", t)).ToArray();
        yield return Pastel;
    }

    private static string Mix(string a, string b, double t)
    {
        var x = (Color)ColorConverter.ConvertFromString(a);
        var y = (Color)ColorConverter.ConvertFromString(b);
        byte L(byte p, byte q) => (byte)Math.Round(p + (q - p) * t);
        return $"#{L(x.R, y.R):x2}{L(x.G, y.G):x2}{L(x.B, y.B):x2}";
    }

    public static Brush BrushOf(string? hex)
    {
        if (hex is null) return Brushes.Transparent;
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch (Exception) { return Brushes.Transparent; }
    }

    // Lives inside the button's own tree so that, when the swatch sits in another popup
    // (an option sheet), clicking the palette does not count as "outside" and close it.
    private readonly Popup _popup = new() { Placement = PlacementMode.Top, StaysOpen = false, AllowsTransparency = true };
    private readonly Ellipse _dot = new() { Width = 18, Height = 18, StrokeThickness = 1 };
    private readonly Line _slash = new() { X1 = 3, Y1 = 15, X2 = 15, Y2 = 3, Stroke = Brushes.Red, StrokeThickness = 1.6 };
    private string? _value;

    public bool AllowNone { get; init; }
    public string NoneLabel { get; init; } = "없음";
    public event Action<string?>? ColorChanged;

    public ColorSwatch(string? value)
    {
        Style = (Style)Application.Current.FindResource("ToolButton");
        Padding = new Thickness(5);
        var g = new Grid { Width = 18, Height = 18 };
        _dot.SetResourceReference(Shape.StrokeProperty, "Hairline");
        g.Children.Add(_dot);
        g.Children.Add(_slash);
        g.Children.Add(_popup);
        _popup.PlacementTarget = this;
        Content = g;
        Value = value;
        Click += (_, _) => Open();
    }

    public string? Value
    {
        get => _value;
        set
        {
            _value = value;
            _dot.Fill = BrushOf(value);
            _slash.Visibility = value is null ? Visibility.Visible : Visibility.Collapsed;
            ToolTip = value ?? L.T(NoneLabel);
        }
    }

    private void Pick(string? hex)
    {
        Value = hex;
        if (hex is not null)
        {
            Recent.Remove(hex);
            Recent.Insert(0, hex);
            if (Recent.Count > 10) Recent.RemoveAt(10);
        }
        ColorChanged?.Invoke(hex);
    }

    private void Open()
    {
        var palette = Palette(Value, AllowNone ? L.T(NoneLabel) : null, hex => { _popup.IsOpen = false; Pick(hex); });
        // Mouse events in the popup bubble to this button (its logical parent): stop them so a
        // click in the palette doesn't "press" the button and reopen it.
        palette.MouseLeftButtonDown += (_, e) => e.Handled = true;
        palette.MouseLeftButtonUp += (_, e) => e.Handled = true;
        _popup.Child = palette;
        _popup.IsOpen = true;
    }

    /// <summary>The palette panel itself (also used inside option popups).</summary>
    public static FrameworkElement Palette(string? current, string? noneLabel, Action<string?> picked)
    {
        var root = new StackPanel { Margin = new Thickness(6) };
        Border Cell(string hex)
        {
            var b = new Border
            {
                Width = 20, Height = 20, Margin = new Thickness(1.5), CornerRadius = new CornerRadius(4),
                Background = BrushOf(hex), BorderThickness = new Thickness(hex == current ? 2 : 1), Cursor = Cursors.Hand, ToolTip = hex,
            };
            b.SetResourceReference(Border.BorderBrushProperty, hex == current ? "Accent" : "Hairline");
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; picked(hex); };
            return b;
        }
        foreach (var row in Rows())
        {
            var r = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var c in row) r.Children.Add(Cell(c));
            root.Children.Add(r);
        }
        if (Recent.Count > 0)
        {
            var lbl = new TextBlock { Text = L.T("최근 사용한 색"), FontSize = 11, Margin = new Thickness(2, 6, 0, 2) };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            root.Children.Add(lbl);
            var r = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var c in Recent) r.Children.Add(Cell(c));
            root.Children.Add(r);
        }
        var bottom = new DockPanel { Margin = new Thickness(1, 8, 1, 0) };
        if (noneLabel is not null)
        {
            var none = new Button { Content = noneLabel, Padding = new Thickness(8, 2, 8, 2) };
            none.Click += (_, _) => picked(null);
            DockPanel.SetDock(none, Dock.Right);
            bottom.Children.Add(none);
        }
        var hexBox = new TextBox { Text = current ?? "#", Width = 90, ToolTip = L.T("색 코드 (#RRGGBB) 입력 후 Enter") };
        hexBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            var t = hexBox.Text.Trim();
            if (!t.StartsWith('#')) t = "#" + t;
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(t);
                picked($"#{c.R:x2}{c.G:x2}{c.B:x2}");
            }
            catch (Exception) { hexBox.SelectAll(); }
        };
        bottom.Children.Add(hexBox);
        root.Children.Add(bottom);
        // 색 편집 ▸ (like Paint): any colour from a spectrum, brightness bar and R / G / B
        var editorHost = new ContentControl { Visibility = Visibility.Collapsed };
        var more = new Button { Content = L.T("색 편집 ▸"), Margin = new Thickness(1, 6, 1, 0), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 2, 8, 2) };
        more.Click += (_, _) =>
        {
            if (editorHost.Content is null) editorHost.Content = new ColorEditor(current, hex => picked(hex));
            editorHost.Visibility = editorHost.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            more.Content = L.T(editorHost.Visibility == Visibility.Visible ? "색 편집 ▾" : "색 편집 ▸");
        };
        root.Children.Add(more);
        root.Children.Add(editorHost);
        return new Border { Style = (Style)Application.Current.FindResource("PopupChrome"), Child = root };
    }
}
