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

    /// <summary>Outcome of <see cref="DetectTurnsAsync"/>.</summary>
    public sealed record TurnScan(List<(long Page, int Turn)> Found, string[] Languages, string? Error);

    /// <summary>
    /// For pages without a text layer (scans): which clockwise turn (0/90/180/270) makes the
    /// content read upright, by recognizing the page four ways with every installed OCR language
    /// and keeping the direction one language reads clearly best. Pages with no clear winner are
    /// left out. Null when Windows OCR is unavailable.
    /// </summary>
    public static Task<TurnScan?> DetectTurnsAsync(FastDeskCore core, IReadOnlyList<long> pages, IProgress<int>? progress = null) => Task.Run(async () =>
    {
        // the profile's OCR languages plus Japanese / Korean / Chinese / English asked for by name:
        // an installed recognizer is not always listed for the profile
        var candidates = OcrEngine.AvailableRecognizerLanguages.ToList();
        foreach (var tag in new[] { "ja", "ja-JP", "ko", "ko-KR", "zh-Hans-CN", "zh-Hant-TW", "en-US" })
        {
            try
            {
                var l = new Language(tag);
                if (OcrEngine.IsLanguageSupported(l)) candidates.Add(l);
            }
            catch { /* unknown tag on this system */ }
        }
        var engines = candidates
            .Select(l => { try { return OcrEngine.TryCreateFromLanguage(l); } catch { return null; } })
            .Where(e => e is not null).Cast<OcrEngine>()
            .GroupBy(e => e.RecognizerLanguage.LanguageTag.Split('-')[0])
            .Select(g => g.First())
            .Take(5).ToList();
        if (engines.Count == 0) return null;
        var langs = engines.Select(e => e.RecognizerLanguage.LanguageTag).ToArray();
        var tmp = Path.Combine(Path.GetTempPath(), "FastDeskOcr");
        Directory.CreateDirectory(tmp);
        var found = new List<(long, int)>();
        string? error = null;
        int done = 0;
        foreach (var id in pages)
        {
            progress?.Report(++done);
            var png = Path.Combine(tmp, $"turn-{id}.png");
            try
            {
                // 200 dpi: small Japanese / Korean print needs ~25 px per character to be read at all
                core.Do("render.page_png", new { page = id, path = png, dpi = 200.0 });
                var file = await StorageFile.GetFileFromPathAsync(png);
                // scores[engine, direction]
                var scores = new int[engines.Count, 4];
                for (int k = 0; k < 4; k++)
                {
                    using var stream = await file.OpenAsync(FileAccessMode.Read);
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    var turn = new BitmapTransform
                    {
                        Rotation = k switch { 1 => BitmapRotation.Clockwise90Degrees, 2 => BitmapRotation.Clockwise180Degrees, 3 => BitmapRotation.Clockwise270Degrees, _ => BitmapRotation.None },
                    };
                    // very large pages: scale down so the longest side fits the OCR limit
                    uint max = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
                    if (max > OcrEngine.MaxImageDimension)
                    {
                        double f = (double)OcrEngine.MaxImageDimension / max;
                        turn.ScaledWidth = (uint)(decoder.PixelWidth * f);
                        turn.ScaledHeight = (uint)(decoder.PixelHeight * f);
                    }
                    using var bmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, turn,
                        ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                    for (int e = 0; e < engines.Count; e++)
                        scores[e, k] = Readable(await engines[e].RecognizeAsync(bmp), engines[e].RecognizerLanguage.LanguageTag);
                }
                // each language decides on its own: the wrong language reads every direction about
                // equally badly, the right one reads one direction far better than the rest
                int? pick = null;
                double bestRatio = 0;
                for (int e = 0; e < engines.Count; e++)
                {
                    int best = 0;
                    for (int k = 1; k < 4; k++) if (scores[e, k] > scores[e, best]) best = k;
                    int second = 0;
                    for (int k = 0; k < 4; k++) if (k != best) second = Math.Max(second, scores[e, k]);
                    double ratio = (scores[e, best] + 1.0) / (second + 1.0);
                    if (scores[e, best] >= 10 && ratio >= 1.6 && ratio > bestRatio) { bestRatio = ratio; pick = best; }
                }
                if (pick is { } t) found.Add((id, t * 90));
            }
            catch (Exception ex) { error ??= ex.Message; }
            finally
            {
                try { File.Delete(png); } catch { /* temp */ }
            }
        }
        return new TurnScan(found, langs, error);
    });

    /// <summary>
    /// How much of a result looks like real text in the engine's own language: kana/kanji for
    /// Japanese, Hangul for Korean, CJK ideographs for Chinese, words of 2+ letters otherwise.
    /// </summary>
    private static int Readable(OcrResult r, string lang)
    {
        static bool Kana(char c) => c is >= '\u3040' and <= '\u30FF';
        static bool Han(char c) => c is >= '\u4E00' and <= '\u9FFF';
        static bool Hangul(char c) => c is >= '\uAC00' and <= '\uD7A3';
        var code = lang.Split('-')[0];
        int n = 0;
        foreach (var line in r.Lines)
            foreach (var w in line.Words)
            {
                var t = w.Text;
                n += code switch
                {
                    "ja" => t.Count(c => Kana(c) || Han(c)),
                    "ko" => t.Count(Hangul),
                    "zh" => t.Count(Han),
                    _ => t.Count(char.IsLetter) is var letters && letters >= 2 && letters * 2 >= t.Length ? letters : 0,
                };
            }
        return n;
    }
}
