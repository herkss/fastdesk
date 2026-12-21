using System.IO;

namespace FastDesk.UI.Services;

/// <summary>Image acquisition front-end. Scanned pages are written to files and handed to the core (`import.scan`).</summary>
public interface IScanSource
{
    string Name { get; }
    bool IsAvailable { get; }
    /// <summary>Acquire one or more pages; returns image file paths (empty when cancelled).</summary>
    IReadOnlyList<string> Acquire(IntPtr owner);
}

/// <summary>
/// WIA 2.0 via the Windows "WIA.CommonDialog" automation object (late-bound, no interop
/// assembly). Windows 10/11 expose virtually all TWAIN-era scanners through WIA drivers; a
/// native TWAIN data source can be added behind <see cref="IScanSource"/>.
/// </summary>
public sealed class WiaScanner : IScanSource
{
    private const string WiaFormatPng = "{B96B3CAF-0728-11D3-9D7B-0000F81EF32E}";
    private const int ScannerDeviceType = 1;

    public string Name => "WIA";

    public bool IsAvailable => Type.GetTypeFromProgID("WIA.CommonDialog") is not null;

    public IReadOnlyList<string> Acquire(IntPtr owner)
    {
        var t = Type.GetTypeFromProgID("WIA.CommonDialog") ?? throw new InvalidOperationException(L.T("WIA를 사용할 수 없습니다."));
        dynamic dialog = Activator.CreateInstance(t)!;
        var dir = Path.Combine(Path.GetTempPath(), "FastDeskScan", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(dir);
        var files = new List<string>();
        try
        {
            // Shows the device picker + scan settings UI. Repeated for multi-page (ADF) jobs.
            dynamic device = dialog.ShowSelectDevice(ScannerDeviceType, true, false);
            if (device is null) return files;
            while (true)
            {
                dynamic item = device.Items[1];
                dynamic? image = dialog.ShowTransfer(item, WiaFormatPng, false);
                if (image is null) break;
                var path = Path.Combine(dir, $"page{files.Count + 1:000}.png");
                image.SaveFile(path);
                files.Add(path);
                if (System.Windows.MessageBox.Show(L.T("다음 페이지를 스캔할까요?"), L.T("스캔"), System.Windows.MessageBoxButton.YesNo) != System.Windows.MessageBoxResult.Yes)
                    break;
            }
        }
        catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x80210064)
        {
            // WIA_S_NO_DEVICE_AVAILABLE / user cancelled
        }
        return files;
    }
}
