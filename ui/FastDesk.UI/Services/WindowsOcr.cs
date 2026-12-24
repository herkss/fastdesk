using System.IO;
using FastDesk.Core;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;

namespace FastDesk.UI.Services;

/// <summary>
/// Built-in Windows 10/11 OCR (no install needed). Used when Tesseract is not present.
/// Pages are rendered by the core at 300 dpi to a temp PNG, recognized, and the text is pushed
/// back into the core's FTS5 index (`ocr.set_text`). Runs entirely off the UI thread.
/// </summary>
public static class WindowsOcr
{
    private static OcrEngine? CreateEngine()
    {
        // Prefer Korean, then Japanese, then whatever the user profile supports.
        foreach (var tag in new[] { "ko", "ja", "en-US" })
        {
            var lang = new Language(tag);
            if (OcrEngine.IsLanguageSupported(lang) && OcrEngine.TryCreateFromLanguage(lang) is { } e) return e;
        }
        return OcrEngine.TryCreateFromUserProfileLanguages();
    }

    public static Task<int> RecognizeAsync(FastDeskCore core, IReadOnlyList<Page> pages) => Task.Run(async () =>
    {
        var engine = CreateEngine() ?? throw new InvalidOperationException(L.T("Windows OCR 언어 팩이 설치되어 있지 않습니다. (설정 → 시간 및 언어 → 언어에서 한국어/일본어 OCR 추가)"));
        var tmp = Path.Combine(Path.GetTempPath(), "FastDeskOcr");
        Directory.CreateDirectory(tmp);
        int done = 0;
        foreach (var p in pages)
        {
            var png = Path.Combine(tmp, $"{p.Id}.png");
            // OcrEngine.MaxImageDimension is ~10000px; 300 dpi A3 fits.
            core.Do("render.page_png", new { page = p.Id, path = png, dpi = 300.0 });
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(png);
                using var stream = await file.OpenAsync(FileAccessMode.Read);
                var decoder = await BitmapDecoder.CreateAsync(stream);
                using var bmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                var result = await engine.RecognizeAsync(bmp);
                var text = string.Join("\n", result.Lines.Select(l => l.Text));
                core.Do("ocr.set_text", new { page = p.Id, text, source = "windows-ocr", lang = engine.RecognizerLanguage.LanguageTag });
                done++;
            }
            finally
            {
                try { File.Delete(png); } catch { /* temp */ }
            }
        }
        return done;
    });

    /// <summary>
    /// For pages without a text layer (scans): which clockwise turn (0/90/180/270) makes the
    /// content read upright, by recognizing a small rendering four ways and keeping the one that
    /// reads best. Pages with no clear winner are left out. Null when Windows OCR is unavailable.
    /// </summary>
    public static Task<List<(long Page, int Turn)>?> DetectTurnsAsync(FastDeskCore core, IReadOnlyList<long> pages) => Task.Run(async () =>
    {
        // Every installed recognizer is tried (Japanese, Korean, English …): a Korean engine reads a
        // Japanese page badly in every direction, the Japanese one reads it well the right way up.
        var engines = OcrEngine.AvailableRecognizerLanguages
            .Select(l => OcrEngine.TryCreateFromLanguage(l))
            .Where(e => e is not null).Cast<OcrEngine>()
            .GroupBy(e => e.RecognizerLanguage.LanguageTag.Split('-')[0])
            .Select(g => g.First())
            .Take(4).ToList();
        if (engines.Count == 0) return null;
        var tmp = Path.Combine(Path.GetTempPath(), "FastDeskOcr");
        Directory.CreateDirectory(tmp);
        var found = new List<(long, int)>();
        foreach (var id in pages)
        {
            var png = Path.Combine(tmp, $"turn-{id}.png");
            try
            {
                core.Do("render.page_png", new { page = id, path = png, dpi = 110.0 });
                var file = await StorageFile.GetFileFromPathAsync(png);
                var scores = new int[4];
                for (int k = 0; k < 4; k++)
                {
                    using var stream = await file.OpenAsync(FileAccessMode.Read);
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    var turn = new BitmapTransform
                    {
                        Rotation = k switch { 1 => BitmapRotation.Clockwise90Degrees, 2 => BitmapRotation.Clockwise180Degrees, 3 => BitmapRotation.Clockwise270Degrees, _ => BitmapRotation.None },
                    };
                    using var bmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, turn,
                        ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                    if (bmp.PixelWidth > OcrEngine.MaxImageDimension || bmp.PixelHeight > OcrEngine.MaxImageDimension) break;
                    foreach (var engine in engines)
                        scores[k] = Math.Max(scores[k], Readable(await engine.RecognizeAsync(bmp)));
                }
                int best = Array.IndexOf(scores, scores.Max());
                int second = scores.Where((_, i) => i != best).DefaultIfEmpty(0).Max();
                // a clear winner with real words: upright reading gives far more than the other ways
                if (scores[best] >= 12 && scores[best] >= second * 2) found.Add((id, best * 90));
            }
            catch { /* unreadable page: leave it as it is */ }
            finally
            {
                try { File.Delete(png); } catch { /* temp */ }
            }
        }
        return found;
    });

    /// <summary>Characters in words that look like real words (2+ letters or Hangul/kana/kanji).</summary>
    private static int Readable(OcrResult r)
    {
        int n = 0;
        foreach (var line in r.Lines)
            foreach (var w in line.Words)
            {
                var t = w.Text;
                int letters = t.Count(char.IsLetterOrDigit);
                bool cjk = t.Any(c => c is >= '\uAC00' and <= '\uD7A3' or >= '\u3040' and <= '\u30FF' or >= '\u4E00' and <= '\u9FFF');
                if (cjk || letters >= 2 && letters * 2 >= t.Length) n += letters;
            }
        return n;
    }
}
