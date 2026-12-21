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
}
