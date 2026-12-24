using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace FastDesk.UI.Services;

/// <summary>
/// Running "as administrator" while the user normally is not (UAC split token). Explorer and the
/// desktop run unelevated, and Windows refuses drag and drop from them into an elevated window.
/// </summary>
internal static class Elevation
{
    private const int TokenElevationType = 18;
    private const int TokenElevationTypeFull = 2;
    private const uint TOKEN_QUERY = 0x0008;

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int cls, out int info, int len, out int retLen);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    /// <summary>True only when elevated through UAC — relaunching then gives a normal window.
    /// (UAC off or the built-in Administrator account: always elevated, nothing to fix.)</summary>
    public static bool IsSplitTokenElevated()
    {
        try
        {
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_QUERY, out var token)) return false;
            try { return GetTokenInformation(token, TokenElevationType, out int t, sizeof(int), out _) && t == TokenElevationTypeFull; }
            finally { CloseHandle(token); }
        }
        catch { return false; }
    }

    /// <summary>Start this program again through Explorer, which runs it unelevated.</summary>
    public static bool RelaunchAsUser()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            // never loop: if Explorer itself is elevated the new start is elevated too
            var mark = Path.Combine(Path.GetTempPath(), "FastDesk.relaunch");
            if (File.Exists(mark) && DateTime.UtcNow - File.GetLastWriteTimeUtc(mark) < TimeSpan.FromSeconds(30)) return false;
            File.WriteAllText(mark, "");
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{exe}\"") { UseShellExecute = false });
            return true;
        }
        catch { return false; }
    }
}
