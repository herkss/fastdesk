using System.Runtime.InteropServices;

namespace FastDesk.Core;

/// <summary>P/Invoke surface of fastdesk_core (Rust cdylib). All strings are UTF-8.</summary>
internal static partial class Native
{
    private const string Lib = "fastdesk_core";

    [LibraryImport(Lib, EntryPoint = "fd_open", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial IntPtr Open(string root, string? optionsJson);

    [LibraryImport(Lib, EntryPoint = "fd_close")]
    internal static partial void Close(IntPtr desk);

    [LibraryImport(Lib, EntryPoint = "fd_call", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial IntPtr Call(IntPtr desk, string method, string argsJson);

    [LibraryImport(Lib, EntryPoint = "fd_free_string")]
    internal static partial void FreeString(IntPtr s);

    [LibraryImport(Lib, EntryPoint = "fd_tile", StringMarshalling = StringMarshalling.Utf8)]
    internal static unsafe partial int Tile(IntPtr desk, string blob, uint page, byte level, uint tx, uint ty,
        byte* buf, uint cap, out uint width, out uint height);

    [LibraryImport(Lib, EntryPoint = "fd_version")]
    internal static partial IntPtr Version();
}
