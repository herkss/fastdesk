using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace FastDesk.UI.Services;

/// <summary>
/// Installs/starts the "FastDesk" Windows printer (printer/FastDeskPrinter). Any application —
/// a browser, Excel, … — can then pick "FastDesk" in its print dialog; the job arrives on the
/// desk currently shown in FastDesk, collected into the day's print binder.
/// </summary>
public static class PrinterSetup
{
    public const string PrinterName = "FastDesk";
    private const string AgentMutex = @"Local\FastDeskPrinterAgent";

    public static string AgentPath => Path.Combine(AppContext.BaseDirectory, "FastDeskPrinter.exe");

    public static bool AgentAvailable => File.Exists(AgentPath);

    /// <summary>The spooler registers every installed printer under this key.</summary>
    public static bool IsInstalled
    {
        get
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Print\Printers\{PrinterName}");
            return k is not null;
        }
    }

    /// <summary>The receiver holds a named mutex while it listens on the printer port.</summary>
    public static bool IsAgentRunning => Mutex.TryOpenExisting(AgentMutex, out var m) && Dispose(m);

    private static bool Dispose(Mutex m)
    {
        m.Dispose();
        return true;
    }

    /// <summary>Start the receiver in this user session (no window) if it isn't running.</summary>
    public static void EnsureAgent(string inboxDir)
    {
        if (!AgentAvailable || !IsInstalled || IsAgentRunning) return;
        var psi = new ProcessStartInfo(AgentPath, "run") { UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["FASTDESK_INBOX"] = inboxDir;
        Process.Start(psi);
    }

    /// <summary>
    /// Install the printer (one UAC prompt) and start the receiver. Runs off the UI thread. The agent
    /// itself reports a failure (with the reason) in a message box.
    /// </summary>
    public static Task<bool> InstallAsync(string inboxDir) => Task.Run(() =>
    {
        if (!AgentAvailable) throw new FileNotFoundException(L.T("FastDeskPrinter.exe를 찾을 수 없습니다."), AgentPath);
        var psi = new ProcessStartInfo(AgentPath, "install /ui") { UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["FASTDESK_INBOX"] = inboxDir;
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        if (p.ExitCode != 0) return false;
        for (int i = 0; i < 20 && !IsAgentRunning; i++) Thread.Sleep(100);
        EnsureAgent(inboxDir);
        return IsInstalled;
    });

    public static Task<bool> UninstallAsync() => Task.Run(() =>
    {
        if (!AgentAvailable) return false;
        using var p = Process.Start(new ProcessStartInfo(AgentPath, "uninstall") { UseShellExecute = false, CreateNoWindow = true })!;
        p.WaitForExit();
        return !IsInstalled;
    });

    /// <summary>Print the Windows test page to FastDesk (end-to-end check of the spooler path).</summary>
    public static void PrintTestPage() =>
        Process.Start(new ProcessStartInfo("rundll32.exe", $"printui.dll,PrintUIEntry /k /n \"{PrinterName}\"") { UseShellExecute = false, CreateNoWindow = true });

    public static string StatusText =>
        !AgentAvailable ? L.T("FastDeskPrinter.exe 없음")
        : !IsInstalled ? L.T("설치되지 않음")
        : IsAgentRunning ? L.T("설치됨 · 수신 대기 중")
        : L.T("설치됨 · 수신기 중지됨");
}
