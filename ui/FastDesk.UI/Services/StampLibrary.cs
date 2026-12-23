using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FastDesk.Core;

namespace FastDesk.UI.Services;

/// <summary>A stamp the user registered from a picture (pasted or from a file).</summary>
public sealed record StampEntry(string Id, string Name, string Blob, double W, double H);

/// <summary>
/// The viewer's stamp library: custom picture stamps kept in the desk settings
/// (<c>stamps.library</c>; the core keeps their images out of garbage collection).
/// </summary>
public static class StampLibrary
{
    private const string Key = "stamps.library";

    public static List<StampEntry> Load(FastDeskCore core)
    {
        try
        {
            var json = core.Call<string?>("settings.get", new { key = Key });
            return json is { Length: > 0 } ? JsonSerializer.Deserialize<List<StampEntry>>(json, Opts) ?? new() : new();
        }
        catch (Exception) { return new(); }
    }

    public static void Save(FastDeskCore core, List<StampEntry> list) =>
        core.Do("settings.set", new { key = Key, value = JsonSerializer.Serialize(list, Opts) });

    private static readonly JsonSerializerOptions Opts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The picture on the clipboard (an image, or a copied image file), if any.</summary>
    public static BitmapSource? ClipboardImage()
    {
        try
        {
            // PNG keeps transparency (browsers, Office); the plain bitmap format loses it
            if (Clipboard.ContainsData("PNG") && Clipboard.GetData("PNG") is MemoryStream png)
                return Decode(png);
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } img) return img;
            if (Clipboard.ContainsFileDropList())
                foreach (string? f in Clipboard.GetFileDropList())
                    if (f is not null && IsImageFile(f)) return FromFile(f);
        }
        catch (Exception) { }
        return null;
    }

    public static bool IsImageFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".webp";

    public static BitmapSource? FromFile(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            return Decode(f);
        }
        catch (Exception) { return null; }
    }

    private static BitmapSource Decode(Stream s)
    {
        var dec = BitmapDecoder.Create(s, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = dec.Frames[0];
        frame.Freeze();
        return frame;
    }

    /// <summary>
    /// Ready a picture for stamping: optionally turn the white background transparent, then trim the
    /// empty margin, so the stamp shows only the seal / signature on the page.
    /// </summary>
    public static BitmapSource Prepare(BitmapSource src, bool clearWhite)
    {
        var bgra = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
        var px = new byte[stride * h];
        bgra.CopyPixels(px, stride, 0);
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * stride + x * 4;
                if (clearWhite)
                {
                    // near-white → transparent, with a soft edge so anti-aliased ink stays smooth
                    int min = Math.Min(px[i], Math.Min(px[i + 1], px[i + 2]));
                    if (min >= 235) px[i + 3] = 0;
                    else if (min >= 200) px[i + 3] = (byte)(px[i + 3] * (235 - min) / 35);
                }
                if (px[i + 3] > 16)
                {
                    if (x < x0) x0 = x;
                    if (x > x1) x1 = x;
                    if (y < y0) y0 = y;
                    if (y > y1) y1 = y;
                }
            }
        if (x1 < 0) { x0 = 0; y0 = 0; x1 = w - 1; y1 = h - 1; } // nothing left: keep it whole
        int pad = 2;
        x0 = Math.Max(0, x0 - pad); y0 = Math.Max(0, y0 - pad);
        x1 = Math.Min(w - 1, x1 + pad); y1 = Math.Min(h - 1, y1 + pad);
        var full = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        var cut = new CroppedBitmap(full, new Int32Rect(x0, y0, x1 - x0 + 1, y1 - y0 + 1));
        cut.Freeze();
        return cut;
    }

    /// <summary>Store the picture as a PNG blob and add it to the library.</summary>
    public static StampEntry Add(FastDeskCore core, BitmapSource img, string name)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"fastdesk-stamp-{Guid.NewGuid():N}.png");
        try
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(img));
            using (var f = File.Create(tmp)) enc.Save(f);
            var r = core.CallRaw("blobs.put_image", new { path = tmp })!;
            var e = new StampEntry(Guid.NewGuid().ToString("N")[..12], name, r["blob"]!.GetValue<string>(),
                r["width"]!.GetValue<double>(), r["height"]!.GetValue<double>());
            var list = Load(core);
            list.Add(e);
            Save(core, list);
            return e;
        }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }

    /// <summary>"새 도장": preview, name and the transparent-background option. Null when cancelled.</summary>
    public static (string Name, bool ClearWhite)? AskNew(Window owner, BitmapSource img, string suggested)
    {
        var w = new Window
        {
            Title = L.T("새 도장 만들기"),
            Owner = owner,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Style = (Style)Application.Current.FindResource(typeof(Window)),
        };
        w.SourceInitialized += (_, _) => WindowStyling.Apply(w);
        var preview = new Image { MaxWidth = 260, MaxHeight = 160, Stretch = Stretch.Uniform, Source = img };
        var checker = new Border { Padding = new Thickness(8), Child = preview, HorizontalAlignment = HorizontalAlignment.Center, Background = Checker(), CornerRadius = new CornerRadius(6) };
        var clear = new CheckBox { Content = L.T("흰 배경을 투명하게 (도장 · 서명 그림에 권장)"), IsChecked = true, Margin = new Thickness(0, 10, 0, 0) };
        void Update() => preview.Source = Prepare(img, clear.IsChecked == true);
        clear.Click += (_, _) => Update();
        Update();
        var name = new TextBox { Text = suggested, Margin = new Thickness(0, 4, 0, 0), MinWidth = 260 };
        var ok = new Button { Content = L.T("도장으로 등록"), IsDefault = true, MinWidth = 100, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = L.T("취소"), IsCancel = true, MinWidth = 80 };
        ok.Click += (_, _) => { w.DialogResult = true; };
        w.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                checker,
                clear,
                new TextBlock { Text = L.T("도장 이름:"), Margin = new Thickness(0, 12, 0, 0) },
                name,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { ok, cancel } },
            },
        };
        w.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        if (w.ShowDialog() != true) return null;
        var n = name.Text.Trim();
        return (n.Length > 0 ? n : suggested, clear.IsChecked == true);
    }

    /// <summary>Checkerboard behind the preview, so a transparent background is visible as such.</summary>
    public static Brush Checker()
    {
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        var grey = new SolidColorBrush(Color.FromRgb(0xE4, 0xE4, 0xE4));
        g.Children.Add(new GeometryDrawing(grey, null, new RectangleGeometry(new Rect(0, 0, 8, 8))));
        g.Children.Add(new GeometryDrawing(grey, null, new RectangleGeometry(new Rect(8, 8, 8, 8))));
        var b = new DrawingBrush(g) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 16, 16), ViewportUnits = BrushMappingMode.Absolute };
        b.Freeze();
        return b;
    }
}
