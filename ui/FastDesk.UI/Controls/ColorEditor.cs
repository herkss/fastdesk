using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FastDesk.UI.Services;

namespace FastDesk.UI.Controls;

/// <summary>
/// 색 편집 (like Paint's "Edit colours"): a hue × saturation field, a brightness bar, R / G / B boxes
/// and a preview; 「이 색 사용」 hands the colour back.
/// </summary>
public sealed class ColorEditor : StackPanel
{
    private const int W = 200, H = 130;
    private double _h, _s = 1, _v = 1;
    private readonly Image _field = new() { Width = W, Height = H, Stretch = Stretch.Fill, Cursor = Cursors.Cross };
    private readonly Image _bar = new() { Width = 16, Height = H, Stretch = Stretch.Fill, Cursor = Cursors.SizeNS };
    private readonly Border _preview = new() { Width = 46, Height = 30, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) };
    private readonly System.Windows.Shapes.Ellipse _mark = new() { Width = 10, Height = 10, Stroke = Brushes.White, StrokeThickness = 2, IsHitTestVisible = false };
    private readonly System.Windows.Shapes.Rectangle _barMark = new() { Width = 22, Height = 3, Fill = Brushes.Black, IsHitTestVisible = false };
    private readonly TextBox _r = Box(), _g = Box(), _b = Box();
    private bool _sync;

    public ColorEditor(string? start, Action<string> use)
    {
        Margin = new Thickness(0, 6, 0, 0);
        if (start is not null)
            try { var c = (Color)ColorConverter.ConvertFromString(start); (_h, _s, _v) = ToHsv(c); } catch (FormatException) { }
        _preview.SetResourceReference(Border.BorderBrushProperty, "Hairline");
        _field.Source = Field();
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var fieldBox = new Canvas { Width = W, Height = H };
        fieldBox.Children.Add(_field);
        fieldBox.Children.Add(_mark);
        var barBox = new Canvas { Width = 22, Height = H, Margin = new Thickness(8, 0, 0, 0) };
        Canvas.SetLeft(_bar, 3);
        barBox.Children.Add(_bar);
        barBox.Children.Add(_barMark);
        row.Children.Add(fieldBox);
        row.Children.Add(barBox);
        Children.Add(row);

        void FieldAt(Point p) { _h = Math.Clamp(p.X / W, 0, 1) * 360; _s = 1 - Math.Clamp(p.Y / H, 0, 1); Update(); }
        void BarAt(Point p) { _v = 1 - Math.Clamp(p.Y / H, 0, 1); Update(); }
        _field.MouseLeftButtonDown += (_, e) => { _field.CaptureMouse(); FieldAt(e.GetPosition(_field)); e.Handled = true; };
        _field.MouseMove += (_, e) => { if (_field.IsMouseCaptured) FieldAt(e.GetPosition(_field)); };
        _field.MouseLeftButtonUp += (_, e) => { _field.ReleaseMouseCapture(); e.Handled = true; };
        _bar.MouseLeftButtonDown += (_, e) => { _bar.CaptureMouse(); BarAt(e.GetPosition(_bar)); e.Handled = true; };
        _bar.MouseMove += (_, e) => { if (_bar.IsMouseCaptured) BarAt(e.GetPosition(_bar)); };
        _bar.MouseLeftButtonUp += (_, e) => { _bar.ReleaseMouseCapture(); e.Handled = true; };

        var nums = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        nums.Children.Add(_preview);
        foreach (var (label, box) in new[] { ("R", _r), ("G", _g), ("B", _b) })
        {
            nums.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 3, 0) });
            box.TextChanged += (_, _) => FromBoxes();
            nums.Children.Add(box);
        }
        Children.Add(nums);
        var ok = new Button { Content = L.T("이 색 사용"), Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(12, 3, 12, 3) };
        ok.Click += (_, _) => use(Hex());
        Children.Add(ok);
        Update();
    }

    private static TextBox Box() => new() { Width = 38, MaxLength = 3, VerticalContentAlignment = VerticalAlignment.Center };

    private string Hex() { var c = FromHsv(_h, _s, _v); return $"#{c.R:x2}{c.G:x2}{c.B:x2}"; }

    private void Update()
    {
        var c = FromHsv(_h, _s, _v);
        _preview.Background = new SolidColorBrush(c);
        _bar.Source = Bar();
        Canvas.SetLeft(_mark, _h / 360 * W - 5);
        Canvas.SetTop(_mark, (1 - _s) * H - 5);
        _mark.Stroke = _v > 0.6 && _s < 0.4 ? Brushes.Black : Brushes.White;
        Canvas.SetTop(_barMark, (1 - _v) * H - 1.5);
        _sync = true;
        _r.Text = c.R.ToString(); _g.Text = c.G.ToString(); _b.Text = c.B.ToString();
        _sync = false;
    }

    private void FromBoxes()
    {
        if (_sync) return;
        if (!byte.TryParse(_r.Text, out var r) || !byte.TryParse(_g.Text, out var g) || !byte.TryParse(_b.Text, out var b)) return;
        (_h, _s, _v) = ToHsv(Color.FromRgb(r, g, b));
        var c = Color.FromRgb(r, g, b);
        _preview.Background = new SolidColorBrush(c);
        _bar.Source = Bar();
        Canvas.SetLeft(_mark, _h / 360 * W - 5);
        Canvas.SetTop(_mark, (1 - _s) * H - 5);
        Canvas.SetTop(_barMark, (1 - _v) * H - 1.5);
    }

    private static BitmapSource Field()
    {
        var px = new byte[W * H * 4];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                var c = FromHsv(x * 360.0 / W, 1 - (double)y / H, 1);
                int i = (y * W + x) * 4;
                px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R; px[i + 3] = 255;
            }
        var bmp = BitmapSource.Create(W, H, 96, 96, PixelFormats.Bgra32, null, px, W * 4);
        bmp.Freeze();
        return bmp;
    }

    private BitmapSource Bar()
    {
        var px = new byte[H * 4];
        for (int y = 0; y < H; y++)
        {
            var c = FromHsv(_h, _s, 1 - (double)y / H);
            px[y * 4] = c.B; px[y * 4 + 1] = c.G; px[y * 4 + 2] = c.R; px[y * 4 + 3] = 255;
        }
        var bmp = BitmapSource.Create(1, H, 96, 96, PixelFormats.Bgra32, null, px, 4);
        bmp.Freeze();
        return bmp;
    }

    public static Color FromHsv(double h, double s, double v)
    {
        h = (h % 360 + 360) % 360;
        double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0.0), < 120 => (x, c, 0.0), < 180 => (0.0, c, x),
            < 240 => (0.0, x, c), < 300 => (x, 0.0, c), _ => (c, 0.0, x),
        };
        byte B(double t) => (byte)Math.Round((t + m) * 255);
        return Color.FromRgb(B(r), B(g), B(b));
    }

    public static (double H, double S, double V) ToHsv(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double h = d == 0 ? 0 : max == r ? 60 * ((g - b) / d % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        return ((h + 360) % 360, max == 0 ? 0 : d / max, max);
    }
}
