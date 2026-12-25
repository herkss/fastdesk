using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FastDesk.Core;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FastDesk.UI.Services;

/// <summary>
/// 바로 세우기 for pages without a text layer: a small document-orientation classifier
/// (PaddlePaddle PP-LCNet, ONNX from RapidOrientation, Apache-2.0) that looks at the whole page and
/// says whether it is turned 0 / 90 / 180 / 270° — no reading, so it works on Japanese without the
/// Japanese OCR pack and on pages with little text.
///
/// Each page is shown to it in all four turns and at three places along its length and the votes
/// are added up (tested 2026-12-25 on 123 pages × 4 turns: documents 95 % right, CAD drawings ~80 %;
/// at a confidence of 3× over the runner-up 37 of 39 documents were decided and none wrongly).
/// Below that the model's pick needs OCR to agree; otherwise the page waits in 바로 세우기 확인.
/// </summary>
public static class OrientationModel
{
    private const int Size = 224, Short = 256;
    /// <summary>Turned on the model alone at this confidence (0 wrong on 123 test pages); below it the
    /// model's pick counts only when OCR, read on its own, comes to the same answer.</summary>
    public const double Sure = 3.0;
    public const double Hint = 1.3;
    private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f }, Std = { 0.229f, 0.224f, 0.225f };
    private static InferenceSession? _session;
    private static bool _failed;

    private static InferenceSession? Session()
    {
        if (_session is not null || _failed) return _session;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "orientation", "rapid_orientation.onnx");
            _session = new InferenceSession(path);
        }
        catch (Exception) { _failed = true; }
        return _session;
    }

    public static bool Available => Session() is not null;

    /// <summary>For each page: the clockwise turn (0/90/180/270, absolute) that makes it upright and how
    /// sure the model is (best vote ÷ runner-up). Pages that could not be rendered are left out.</summary>
    public static Task<List<(long Page, int Turn, double Confidence)>> DetectAsync(FastDeskCore core, IReadOnlyList<Page> pages, IProgress<int>? progress = null) => Task.Run(() =>
    {
        var found = new List<(long, int, double)>();
        if (Session() is not { } session) return found;
        var tmp = Path.Combine(Path.GetTempPath(), "FastDeskOrient");
        Directory.CreateDirectory(tmp);
        int n = 0;
        foreach (var p in pages)
        {
            progress?.Report(++n);
            var png = Path.Combine(tmp, $"{p.Id}.png");
            try
            {
                // source orientation (no user turn), short side ≈ 256 px like the model was trained
                double dpi = Math.Clamp(Short / Math.Max(1, Math.Min(p.Width, p.Height)) * 72, 8, 200);
                core.Do("render.page_png", new { page = p.Id, path = png, dpi });
                var src = Load(png);
                var votes = new double[4];
                for (int k = 0; k < 4; k++)
                {
                    BitmapSource turned = k == 0 ? src : Freeze(new TransformedBitmap(src, new RotateTransform(90 * k)));
                    foreach (var crop in Crops(turned))
                    {
                        var pr = Run(session, crop);
                        // the picture was turned k·90° more than the page: its label is the page's + k
                        for (int c = 0; c < 4; c++) votes[c] += pr[(c + k) % 4];
                    }
                }
                int best = Array.IndexOf(votes, votes.Max());
                double second = votes.Where((_, i) => i != best).Max();
                // the model names how far the page is turned clockwise; turning it back makes it upright
                found.Add((p.Id, (360 - best * 90) % 360, votes[best] / Math.Max(second, 1e-6)));
            }
            catch (Exception) { /* unreadable page: left for OCR / the check window */ }
            finally { try { File.Delete(png); } catch (IOException) { } }
        }
        return found;
    });

    private static BitmapSource Freeze(BitmapSource b) { b.Freeze(); return b; }

    private static BitmapSource Load(string png)
    {
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.UriSource = new Uri(png);
        img.EndInit();
        img.Freeze();
        // exactly short side 256, as in the tests
        double k = (double)Short / Math.Min(img.PixelWidth, img.PixelHeight);
        BitmapSource s = Math.Abs(k - 1) > 0.01 ? new TransformedBitmap(img, new ScaleTransform(k, k)) : img;
        var bgra = new FormatConvertedBitmap(s, PixelFormats.Bgra32, null, 0);
        bgra.Freeze();
        return bgra;
    }

    /// <summary>Three 224 × 224 windows along the long side (15 %, 50 %, 85 %), centred across.</summary>
    private static IEnumerable<BitmapSource> Crops(BitmapSource s)
    {
        int w = s.PixelWidth, h = s.PixelHeight;
        foreach (var f in new[] { 0.15, 0.5, 0.85 })
        {
            int x = w > h ? (int)((w - Size) * f) : (w - Size) / 2;
            int y = h >= w ? (int)((h - Size) * f) : (h - Size) / 2;
            x = Math.Clamp(x, 0, Math.Max(0, w - Size));
            y = Math.Clamp(y, 0, Math.Max(0, h - Size));
            int cw = Math.Min(Size, w - x), ch = Math.Min(Size, h - y);
            yield return Freeze(new CroppedBitmap(s, new Int32Rect(x, y, cw, ch)));
        }
    }

    private static float[] Run(InferenceSession session, BitmapSource crop)
    {
        int w = crop.PixelWidth, h = crop.PixelHeight;
        var px = new byte[w * h * 4];
        crop.CopyPixels(px, w * 4, 0);
        var t = new DenseTensor<float>(new[] { 1, 3, Size, Size });
        // white outside a short crop (pages smaller than 224 on a side)
        for (int c = 0; c < 3; c++)
        {
            float white = (1f - Mean[c]) / Std[c];
            for (int y = 0; y < Size; y++) for (int x = 0; x < Size; x++) t[0, c, y, x] = white;
        }
        for (int y = 0; y < h && y < Size; y++)
            for (int x = 0; x < w && x < Size; x++)
            {
                int i = (y * w + x) * 4; // B G R A
                t[0, 0, y, x] = (px[i + 2] / 255f - Mean[0]) / Std[0];
                t[0, 1, y, x] = (px[i + 1] / 255f - Mean[1]) / Std[1];
                t[0, 2, y, x] = (px[i] / 255f - Mean[2]) / Std[2];
            }
        using var r = session.Run(new[] { NamedOnnxValue.CreateFromTensor(session.InputMetadata.Keys.First(), t) });
        return r.First().AsEnumerable<float>().ToArray();
    }
}
