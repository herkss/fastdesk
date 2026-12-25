using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FastDesk.Core;
using FastDesk.UI.Controls;
using FastDesk.UI.Services;
using SkiaSharp;

namespace FastDesk.UI;

/// <summary>
/// 영역 복사: drag a rectangle over the page, Ctrl+C copies it as a picture (exactly as shown —
/// annotations, masks, rotation) to the Windows clipboard; Ctrl+V in another document's viewer
/// pastes it there as an image at the same size (other programs paste it as a normal picture).
/// </summary>
public partial class ViewerWindow
{
    /// <summary>Clipboard format telling FastDesk the picture's size on the page it came from.</summary>
    private const string RegionFormat = "FastDesk.Region";
    private const double RegionDpi = 220;

    private void CopyRegion(SKRect r)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"fastdesk-region-{Guid.NewGuid():N}.png");
        try
        {
            _core.Do("render.region_png", new { page = CurrentPage.Id, path = tmp, dpi = RegionDpi, x = r.Left, y = r.Top, w = r.Width, h = r.Height });
            var bytes = File.ReadAllBytes(tmp);
            var img = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var data = new DataObject();
            data.SetImage(img);                       // any program
            data.SetData("PNG", new MemoryStream(bytes)); // programs that keep PNG (and FastDesk)
            data.SetData(RegionFormat, JsonSerializer.Serialize(new { w = r.Width, h = r.Height }));
            Clipboard.SetDataObject(data, copy: true);
            PageCanvas.ForgetClipboard();
            Hint.Text = L.F("영역을 복사했습니다 ({0:0} × {1:0} mm) — 다른 문서에서 Ctrl+V로 붙여넣으세요", r.Width / 72 * 25.4, r.Height / 72 * 25.4);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "FastDesk"); }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }

    /// <summary>Paste a picture onto the current page as an image (a copied region keeps its size).</summary>
    private void PastePicture(BitmapSource picture)
    {
        double w = picture.PixelWidth * 0.75, h = picture.PixelHeight * 0.75; // 96 dpi screen pictures
        try
        {
            if (Clipboard.ContainsData(RegionFormat) && Clipboard.GetData(RegionFormat) is string json
                && JsonSerializer.Deserialize<JsonElement>(json) is var size)
            {
                w = size.GetProperty("w").GetDouble();
                h = size.GetProperty("h").GetDouble();
            }
        }
        catch (Exception) { }
        // The image annotation lives in the page's own orientation: turn the picture so it shows upright.
        int rot = (((int)CurrentPage.Rotation % 360) + 360) % 360;
        BitmapSource upright = picture;
        if (rot != 0)
        {
            var t = new TransformedBitmap(picture, new RotateTransform(-rot));
            t.Freeze();
            upright = t;
        }
        var tmp = Path.Combine(Path.GetTempPath(), $"fastdesk-paste-{Guid.NewGuid():N}.png");
        try
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(upright));
            using (var f = File.Create(tmp)) enc.Save(f);
            var r = _core.CallRaw("blobs.put_image", new { path = tmp })!;
            Canvas.PasteImage(r["blob"]!.GetValue<string>(), w, h);
            SetTool(Tool.Select);
            Hint.Text = L.T("붙여넣었습니다 — 끌어서 옮기고, 모서리·변의 네모 손잡이를 끌면 그 방향으로 크기가 바뀝니다 (Ctrl+끌기: 비율 유지)");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "FastDesk"); }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }
}
