using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FastDesk.UI.Services;

namespace FastDesk.UI;

/// <summary>
/// DocuWorks documents (.xdw / .xbd) become PDFs on the canvas: FastDesk does not read the format
/// itself (it is closed), it asks the installed DocuWorks / DocuWorks Viewer Light to print the file
/// to the FastDesk printer, and the printout arrives like any other print job.
/// </summary>
public partial class MainWindow
{
    internal static bool IsDocuWorks(string path) =>
        path.EndsWith(".xdw", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".xbd", StringComparison.OrdinalIgnoreCase);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDefaultPrinter(StringBuilder? buffer, ref int size);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDefaultPrinter(string name);

    private static string? DefaultPrinter()
    {
        int size = 0;
        GetDefaultPrinter(null, ref size);
        if (size <= 0) return null;
        var sb = new StringBuilder(size);
        return GetDefaultPrinter(sb, ref size) ? sb.ToString() : null;
    }

    private async void ConvertDocuWorks(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return;
        if (!PrinterSetup.IsInstalled)
        {
            Status(L.T("DocuWorks 문서를 PDF로 바꾸려면 FastDesk 프린터가 필요합니다 — 설정 → FastDesk 가상 프린터 → 설치 / 복구"), error: true);
            return;
        }
        PrinterSetup.EnsureAgent(_core.Status().InboxDir);
        var verbs = new ProcessStartInfo(files[0]) { UseShellExecute = true }.Verbs;
        bool printTo = verbs.Contains("printto", StringComparer.OrdinalIgnoreCase);
        bool print = verbs.Contains("print", StringComparer.OrdinalIgnoreCase);
        if (!printTo && !print)
        {
            Status(L.T("DocuWorks 문서를 열 프로그램이 없습니다. 무료 DocuWorks Viewer Light(후지필름)를 설치하면 PDF로 바꿔 캔버스에 놓을 수 있습니다."), error: true);
            return;
        }
        Status(L.F("DocuWorks 문서 {0}개를 PDF로 바꾸는 중… (DocuWorks 프로그램이 FastDesk 프린터로 인쇄합니다)", files.Count));
        // "print to" names the printer; a plain "print" goes to the default printer, so FastDesk is
        // made the default for the moment and the previous default is put back afterwards
        string? previous = null;
        if (!printTo)
        {
            previous = DefaultPrinter();
            if (!SetDefaultPrinter(PrinterSetup.PrinterName)) { Status(L.T("FastDesk 프린터를 기본 프린터로 잠시 바꾸지 못했습니다."), error: true); return; }
        }
        try
        {
            foreach (var f in files)
            {
                try
                {
                    var psi = new ProcessStartInfo(f) { UseShellExecute = true, Verb = printTo ? "printto" : "print", WindowStyle = ProcessWindowStyle.Minimized };
                    if (printTo) psi.Arguments = $"\"{PrinterSetup.PrinterName}\"";
                    using var p = Process.Start(psi);
                    // one at a time: the DocuWorks program hands each job to the spooler
                    if (p is not null) await Task.Run(() => p.WaitForExit(60_000));
                    else await Task.Delay(4000);
                }
                catch (Exception ex) { Status(Path.GetFileName(f) + ": " + ex.Message, error: true); }
            }
            if (previous is not null) await Task.Delay(8000); // let the last job reach the spooler first
        }
        finally
        {
            if (previous is not null) SetDefaultPrinter(previous);
        }
    }
}
