using System.Runtime.InteropServices;

namespace FastDesk.Printer;

/// <summary>Minimal winspool interop to read the active job's document name (used as the inbox card title).</summary>
internal static class Spooler
{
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
