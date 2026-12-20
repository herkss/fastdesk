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
//   FastDeskPrinter.exe              run the receiver (also used by the autostart entry)
//   FastDeskPrinter.exe install      create port + printer and enable autostart (elevates)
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
        var cmd = args.FirstOrDefault()?.ToLowerInvariant() ?? "run";
        try
        {
            return cmd switch
            {
                "install" => Install(),
                "uninstall" => Uninstall(),
                "run" => Run(),
                _ => Usage(),
            };
        }
        catch (Exception ex)
        {
            Log("fatal: " + ex);
            return 1;
        }
    }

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

    private static int Install()
    {
        if (!IsAdmin())
        {
            int rc = Elevate("install");
            if (rc == 0)
            {
                EnableAutostart();
                // Start the receiver in this (non-elevated) user session.
                Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "run") { UseShellExecute = false, CreateNoWindow = true });
            }
            return rc;
        }
        int r = PowerShell(
            "$ErrorActionPreference = 'Stop'; " +
            // The driver ships with Windows 10/11 but the optional feature can be switched off.
            $"if (-not (Get-PrinterDriver -Name '{DriverName}' -ErrorAction SilentlyContinue)) {{ " +
            "Enable-WindowsOptionalFeature -Online -FeatureName Printing-PrintToPDFServices-Features -All -NoRestart | Out-Null }; " +
            $"if (-not (Get-PrinterPort -Name '{PortName}' -ErrorAction SilentlyContinue)) {{ Add-PrinterPort -Name '{PortName}' }}; " +
            $"if (-not (Get-Printer -Name '{PrinterName}' -ErrorAction SilentlyContinue)) {{ Add-Printer -Name '{PrinterName}' -DriverName '{DriverName}' -PortName '{PortName}' }}");
        Log(r == 0 ? "printer installed" : $"printer install failed ({r})");
        return r;
    }

    private static int Uninstall()
    {
        DisableAutostart();
        if (!IsAdmin()) return Elevate("uninstall");
        return PowerShell(
            $"Remove-Printer -Name '{PrinterName}' -ErrorAction SilentlyContinue; Remove-PrinterPort -Name '{PortName}' -ErrorAction SilentlyContinue");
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
