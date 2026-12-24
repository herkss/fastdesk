// FastDesk virtual printer (user-mode, no kernel driver).
//
//   * The "FastDesk" printer uses Windows' built-in "Microsoft Print To PDF" driver, so every
//     application prints a standard PDF.
//   * Its port is a Local Port whose name is a named pipe: \\.\pipe\FastDeskPrinter.
//     The spooler writes the rendered PDF into the pipe.
//   * This agent (one per user session, auto-started) owns the pipe, receives each job and drops
//     it atomically into %AppData%\FastDesk\Inbox (job.pdf + job.json sidecar). The FastDesk
//     core watches that spool directory and shows the inbox card in well under 0.5 s.
//
// Usage:
//   FastDeskPrinter.exe              double-click: install the printer if missing (asks first) and report
//   FastDeskPrinter.exe run          run the receiver (used by the autostart entry and by FastDesk)
//   FastDeskPrinter.exe install      create port + printer and enable autostart (elevates); add /ui to
//                                    show the result in a message box (installer, double-click)
//   FastDeskPrinter.exe uninstall    remove printer + port + autostart (elevates)
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace FastDesk.Printer;

internal static class Program
{
    public const string PrinterName = "FastDesk";
    public const string PipeName = "FastDeskPrinter";
    public const string PortName = @"\\.\pipe\" + PipeName;
    public const string DriverName = "Microsoft Print To PDF";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private static string InboxDir => Environment.GetEnvironmentVariable("FASTDESK_INBOX")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastDesk", "Inbox");

    private static string LogFile => Path.Combine(Path.GetTempPath(), "FastDeskPrinter.log");

    [STAThread]
    private static int Main(string[] args)
    {
        var cmd = args.FirstOrDefault()?.ToLowerInvariant() ?? "setup";
        bool ui = cmd == "setup" || args.Any(a => a.Equals("/ui", StringComparison.OrdinalIgnoreCase));
        try
        {
            return cmd switch
            {
                "setup" => Setup(),
                "install" => Install(ui),
                "uninstall" => Uninstall(),
                "run" => Run(),
                _ => Usage(),
            };
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Log("cancelled at the administrator prompt");
            if (ui) Message(T("관리자 확인 창에서 취소되어 프린터를 설치하지 않았습니다.", "Cancelled at the administrator prompt; the printer was not installed."), error: true);
            return 1;
        }
        catch (Exception ex)
        {
            Log("fatal: " + ex);
            if (ui) Message(T("오류: ", "Error: ") + ex.Message, error: true);
            return 1;
        }
    }

    // ---------------------------------------------------------------- messages

    private static bool Korean => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko";

    private static string T(string ko, string en) => Korean ? ko : en;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    private const uint MbIconError = 0x10, MbIconQuestion = 0x20, MbIconInfo = 0x40, MbYesNo = 0x4, MbTopMost = 0x40000, MbSetForeground = 0x10000;

    private static void Message(string text, bool error = false) =>
        MessageBoxW(IntPtr.Zero, text, T("FastDesk 프린터", "FastDesk Printer"), (error ? MbIconError : MbIconInfo) | MbTopMost | MbSetForeground);

    private static bool Ask(string text) =>
        MessageBoxW(IntPtr.Zero, text, T("FastDesk 프린터", "FastDesk Printer"), MbYesNo | MbIconQuestion | MbTopMost | MbSetForeground) == 6;

    private static int Usage()
    {
        Console.Error.WriteLine("FastDeskPrinter [run|install|uninstall]");
        return 2;
    }

    private static void Log(string s)
    {
        try { File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {s}{Environment.NewLine}"); } catch { }
    }

    // ---------------------------------------------------------------- receiver

    private static int Run()
    {
        using var single = new Mutex(true, @"Local\FastDeskPrinterAgent", out bool first);
        if (!first) return 0; // already running in this session
        Directory.CreateDirectory(InboxDir);
        Log($"listening on {PortName} → {InboxDir}");
        while (true)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                pipe.WaitForConnection();
                // Receive on a worker so a new pipe instance is listening again immediately
                // (back-to-back jobs from the spooler never find the port busy).
                var connected = pipe;
                pipe = null;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { ReceiveJob(connected); }
                    catch (Exception ex) { Log("job failed: " + ex.Message); }
                    finally { connected.Dispose(); }
                });
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                Log("listen failed: " + ex.Message);
                Thread.Sleep(200);
            }
        }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        // The spooler (LocalSystem) must be able to write; the current user owns the pipe.
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.None, 1 << 20, 1 << 20, sec);
    }

    private static void ReceiveJob(NamedPipeServerStream pipe)
    {
        var stamp = DateTime.Now;
        var title = CurrentJobTitle() ?? $"Print {stamp:yyyy-MM-dd HH-mm-ss}";
        var baseName = $"print-{stamp:yyyyMMdd-HHmmss-fff}-{Environment.CurrentManagedThreadId}";
        var tmp = Path.Combine(InboxDir, baseName + ".pdf.part");
        long size;
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            pipe.CopyTo(f, 1 << 20);
            size = f.Length;
        }
        if (size == 0)
        {
            File.Delete(tmp);
            return;
        }
        // Sidecar first, then atomic rename of the PDF: the core never sees a half-written job.
        File.WriteAllText(Path.Combine(InboxDir, baseName + ".json"), JsonSerializer.Serialize(new { title, printed_at = stamp.ToString("O") }));
        File.Move(tmp, Path.Combine(InboxDir, baseName + ".pdf"));
        Log($"job '{title}' {size} bytes → {baseName}.pdf");
        EnsureFastDesk();
    }

    private static readonly object StartLock = new();
    private static DateTime _lastStart;

    /// <summary>
    /// FastDesk closed when a job arrives: start it, so the printout is placed on the canvas right
    /// away (it picks up the waiting job from the Inbox as it starts).
    /// </summary>
    private static void EnsureFastDesk()
    {
        lock (StartLock)
        {
            try
            {
                int session = Process.GetCurrentProcess().SessionId;
                if (Process.GetProcessesByName("FastDesk").Any(p => p.SessionId == session)) return;
                // several jobs at once: one start is enough
                if (DateTime.UtcNow - _lastStart < TimeSpan.FromSeconds(20)) return;
                var exe = Path.Combine(AppContext.BaseDirectory, "FastDesk.exe");
                if (!File.Exists(exe)) return;
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory });
                _lastStart = DateTime.UtcNow;
                Log("started FastDesk for the printout");
            }
            catch (Exception ex) { Log("could not start FastDesk: " + ex.Message); }
        }
    }

    /// <summary>Document name of the job currently printing on the FastDesk queue (best effort, via WMI-free spooler API).</summary>
    private static string? CurrentJobTitle()
    {
        try { return Spooler.CurrentJobDocumentName(PrinterName); }
        catch { return null; }
    }

    // ---------------------------------------------------------------- install / uninstall

    private static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private static int Elevate(string verb)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!, verb) { UseShellExecute = true, Verb = "runas" };
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        return p.ExitCode;
    }

    private static int PowerShell(string script)
    {
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{script.Replace("\"", "\\\"")}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (err.Length > 0) Log("powershell: " + err.Trim());
        return p.ExitCode;
    }

    /// <summary>Double-click: report the state, installing the printer first when it is missing.</summary>
    private static int Setup()
    {
        if (Spooler.PrinterExists(PrinterName))
        {
            EnableAutostart();
            StartReceiver();
            Message(T("FastDesk 프린터가 설치되어 있습니다.\n\n다른 프로그램의 인쇄 창에서 프린터로 \"FastDesk\"를 고르면 FastDesk 캔버스로 들어옵니다.",
                      "The FastDesk printer is installed.\n\nPick \"FastDesk\" as the printer in any program's print dialog and the document lands on the FastDesk canvas."));
            return 0;
        }
        if (!Ask(T("FastDesk 프린터가 아직 설치되어 있지 않습니다. 지금 설치할까요?\n(관리자 확인 창이 한 번 표시됩니다)",
                   "The FastDesk printer is not installed yet. Install it now?\n(An administrator prompt appears once)"))) return 1;
        return Install(ui: true);
    }

    private static int Install(bool ui)
    {
        if (!IsAdmin())
        {
            int rc = Elevate(ui ? "install /ui" : "install");
            if (rc == 0)
            {
                EnableAutostart();
                StartReceiver();
            }
            return rc;
        }
        int r = InstallPrinter(out string error);
        // Elevated by UAC this is still the signed-in user's HKCU, so the receiver starts at sign-in.
        EnableAutostart();
        if (ui)
        {
            if (r == 0)
                Message(T("FastDesk 프린터를 설치했습니다.\n\n다른 프로그램의 인쇄 창에서 프린터로 \"FastDesk\"를 고르세요. (인쇄 창이 이미 열려 있었다면 다시 여세요)",
                          "The FastDesk printer is installed.\n\nPick \"FastDesk\" as the printer in any program's print dialog. (Reopen a print dialog that was already open.)"));
            else
                Message(T("FastDesk 프린터를 설치하지 못했습니다.\n\n", "The FastDesk printer could not be installed.\n\n") + error +
                        T("\n\n자세한 기록: ", "\n\nDetails: ") + LogFile, error: true);
        }
        return r;
    }

    /// <summary>Port, then printer, straight through the spooler API; PowerShell only as a fallback.</summary>
    private static int InstallPrinter(out string error)
    {
        error = "";
        int port = Spooler.AddLocalPort(PortName);
        Log(port == 0 ? $"port {PortName} ready" : $"add port failed: {Describe(port)}");

        int printer = port == 0 ? Spooler.AddLocalPrinter(PrinterName, PortName, DriverName) : -1;
        if (printer == Spooler.ErrorUnknownPrinterDriver)
        {
            // The driver ships with Windows 10/11, but the optional feature can be switched off.
            Log($"driver '{DriverName}' missing, enabling Microsoft Print to PDF");
            EnablePrintToPdf();
            printer = Spooler.AddLocalPrinter(PrinterName, PortName, DriverName);
        }
        if (printer > 0) Log($"add printer failed: {Describe(printer)}");

        if (!Spooler.PrinterExists(PrinterName))
        {
            Log("falling back to PowerShell");
            PowerShell(
                "$ErrorActionPreference = 'Stop'; " +
                $"if (-not (Get-PrinterDriver -Name '{DriverName}' -ErrorAction SilentlyContinue)) {{ " +
                "Enable-WindowsOptionalFeature -Online -FeatureName Printing-PrintToPDFServices-Features -All -NoRestart | Out-Null }; " +
                $"if (-not (Get-PrinterPort -Name '{PortName}' -ErrorAction SilentlyContinue)) {{ Add-PrinterPort -Name '{PortName}' }}; " +
                $"if (-not (Get-Printer -Name '{PrinterName}' -ErrorAction SilentlyContinue)) {{ Add-Printer -Name '{PrinterName}' -DriverName '{DriverName}' -PortName '{PortName}' }}");
        }

        if (Spooler.PrinterExists(PrinterName))
        {
            Log("printer installed");
            return 0;
        }
        error = printer == Spooler.ErrorUnknownPrinterDriver
            ? T($"Windows의 \"{DriverName}\" 기능이 꺼져 있습니다. [설정 → 앱 → 선택적 기능 → Windows 기능 더 보기]에서 \"Microsoft Print to PDF\"를 켠 뒤 다시 설치하세요.",
                $"Windows' \"{DriverName}\" feature is off. Turn on \"Microsoft Print to PDF\" in Windows Features, then install again.")
            : port != 0 ? T("프린터 포트를 만들지 못했습니다: ", "Could not create the printer port: ") + Describe(port)
            : printer > 0 ? T("프린터를 추가하지 못했습니다: ", "Could not add the printer: ") + Describe(printer)
            : T("인쇄 스풀러 서비스가 실행 중인지 확인하세요.", "Make sure the Print Spooler service is running.");
        Log("printer install failed: " + error);
        return 1;
    }

    private static string Describe(int win32) => $"{new System.ComponentModel.Win32Exception(win32).Message} ({win32})";

    private static void EnablePrintToPdf()
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "dism.exe"),
            "/online /enable-feature /featurename:Printing-PrintToPDFServices-Features /all /norestart /quiet")
        { UseShellExecute = false, CreateNoWindow = true };
        try
        {
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            Log($"dism exit {p.ExitCode}");
        }
        catch (Exception ex) { Log("dism failed: " + ex.Message); }
    }

    private static void StartReceiver()
    {
        try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "run") { UseShellExecute = false, CreateNoWindow = true }); }
        catch (Exception ex) { Log("receiver start failed: " + ex.Message); }
    }

    private static int Uninstall()
    {
        DisableAutostart();
        if (!IsAdmin()) return Elevate("uninstall");
        Spooler.DeletePrinter(PrinterName);
        Spooler.DeleteLocalPort(PortName);
        return Spooler.PrinterExists(PrinterName) ? 1 : 0;
    }

    private static void EnableAutostart()
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        k.SetValue("FastDeskPrinter", $"\"{Environment.ProcessPath}\" run");
    }

    private static void DisableAutostart()
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        k.DeleteValue("FastDeskPrinter", throwOnMissingValue: false);
    }
}
