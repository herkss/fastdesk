using System.Runtime.InteropServices;

namespace FastDesk.Printer;

/// <summary>
/// Minimal winspool interop: the active job's document name (used as the inbox card title), and
/// installing the port + printer directly through the spooler — no PowerShell, which security
/// software and group policy often block when it is started hidden.
/// </summary>
internal static class Spooler
{
    public const int ErrorAlreadyExists = 183;
    public const int ErrorUnknownPrinterDriver = 1797;
    public const int ErrorPrinterAlreadyExists = 1802;

    [StructLayout(LayoutKind.Sequential)]
    private struct PRINTER_DEFAULTS
    {
        public IntPtr pDatatype, pDevMode;
        public uint DesiredAccess;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PRINTER_INFO_2
    {
        public string? pServerName, pPrinterName, pShareName, pPortName, pDriverName, pComment, pLocation;
        public IntPtr pDevMode;
        public string? pSepFile, pPrintProcessor, pDatatype, pParameters;
        public IntPtr pSecurityDescriptor;
        public uint Attributes, Priority, DefaultPriority, StartTime, UntilTime, Status, cJobs, AveragePPM;
    }

    private const uint ServerAccessAdminister = 0x1;
    private const uint PrinterAllAccess = 0xF000C;
    private const uint PrinterAttributeLocal = 0x40;

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinterEx(string name, out IntPtr handle, ref PRINTER_DEFAULTS defaults);

    [DllImport("winspool.drv", EntryPoint = "XcvDataW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool XcvData(IntPtr h, string dataName, byte[] input, uint cbInput, IntPtr output, uint cbOutput, out uint needed, out uint status);

    [DllImport("winspool.drv", EntryPoint = "AddPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddPrinter(string? server, uint level, ref PRINTER_INFO_2 info);

    [DllImport("winspool.drv", EntryPoint = "DeletePrinter", SetLastError = true)]
    private static extern bool DeletePrinterHandle(IntPtr h);

    /// <summary>True when the spooler knows a printer by this name.</summary>
    public static bool PrinterExists(string printer)
    {
        if (!OpenPrinter(printer, out var h, IntPtr.Zero)) return false;
        ClosePrinter(h);
        return true;
    }

    /// <summary>Create a Local Port (any name, here a named pipe) through the Local Port monitor. Returns 0 or a Win32 error.</summary>
    public static int AddLocalPort(string port)
    {
        var defaults = new PRINTER_DEFAULTS { DesiredAccess = ServerAccessAdminister };
        if (!OpenPrinterEx(",XcvMonitor Local Port", out var h, ref defaults)) return Marshal.GetLastWin32Error();
        try
        {
            var data = System.Text.Encoding.Unicode.GetBytes(port + "\0");
            if (!XcvData(h, "AddPort", data, (uint)data.Length, IntPtr.Zero, 0, out _, out uint status)) return Marshal.GetLastWin32Error();
            return status is 0 or ErrorAlreadyExists ? 0 : (int)status;
        }
        finally { ClosePrinter(h); }
    }

    /// <summary>Add a local printer on an existing port and driver. Returns 0 (also when it already exists) or a Win32 error.</summary>
    public static int AddLocalPrinter(string printer, string port, string driver)
    {
        var info = new PRINTER_INFO_2
        {
            pPrinterName = printer,
            pPortName = port,
            pDriverName = driver,
            pPrintProcessor = "winprint",
            pDatatype = "RAW",
            pComment = "FastDesk",
            Attributes = PrinterAttributeLocal,
        };
        var h = AddPrinter(null, 2, ref info);
        if (h == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return err == ErrorPrinterAlreadyExists ? 0 : err;
        }
        ClosePrinter(h);
        return 0;
    }

    /// <summary>Remove the printer (best effort).</summary>
    public static void DeletePrinter(string printer)
    {
        var defaults = new PRINTER_DEFAULTS { DesiredAccess = PrinterAllAccess };
        if (!OpenPrinterEx(printer, out var h, ref defaults)) return;
        try { DeletePrinterHandle(h); }
        finally { ClosePrinter(h); }
    }

    /// <summary>Remove a Local Port (best effort).</summary>
    public static void DeleteLocalPort(string port)
    {
        var defaults = new PRINTER_DEFAULTS { DesiredAccess = ServerAccessAdminister };
        if (!OpenPrinterEx(",XcvMonitor Local Port", out var h, ref defaults)) return;
        try
        {
            var data = System.Text.Encoding.Unicode.GetBytes(port + "\0");
            XcvData(h, "DeletePort", data, (uint)data.Length, IntPtr.Zero, 0, out _, out _);
        }
        finally { ClosePrinter(h); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct JOB_INFO_1
    {
        public uint JobId;
        public IntPtr pPrinterName, pMachineName, pUserName, pDocument, pDatatype, pStatus;
        public uint Status, Priority, Position, TotalPages, PagesPrinted;
        public SYSTEMTIME Submitted;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME { public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds; }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string name, out IntPtr handle, IntPtr defaults);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr handle);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumJobs(IntPtr h, uint first, uint count, uint level, IntPtr buf, uint cb, out uint needed, out uint returned);

    public static string? CurrentJobDocumentName(string printer)
    {
        if (!OpenPrinter(printer, out var h, IntPtr.Zero)) return null;
        try
        {
            EnumJobs(h, 0, 16, 1, IntPtr.Zero, 0, out uint needed, out _);
            if (needed == 0) return null;
            var buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!EnumJobs(h, 0, 16, 1, buf, needed, out _, out uint n) || n == 0) return null;
                int size = Marshal.SizeOf<JOB_INFO_1>();
                // The oldest job in the queue is the one being written to our port.
                var job = Marshal.PtrToStructure<JOB_INFO_1>(buf);
                var name = Marshal.PtrToStringUni(job.pDocument);
                return string.IsNullOrWhiteSpace(name) ? null : Path.GetFileNameWithoutExtension(name.Trim()) is { Length: > 0 } s ? s : name.Trim();
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { ClosePrinter(h); }
    }
}
