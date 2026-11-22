using System;
using System.Runtime.InteropServices;

namespace Buckminster.Ffi;

// The hand-written half of the raw import layer: only buckminster_last_error_message (guard-less, see the Rust side). Everything generated, including Library, is in Generated/NativeMethods.g.cs. Convention: native snake_case names, FfiCode returns, out-params unspecified on nonzero return.
internal static partial class NativeMethods
{
    [LibraryImport(Library)]
    private static partial IntPtr buckminster_last_error_message();

    // Null when the last buckminster_* call on this thread succeeded. The pointer is valid only until the next buckminster_* call on this thread (this read excepted), so copy immediately.
    internal static string? LastErrorMessage()
    {
        return Marshal.PtrToStringUTF8(buckminster_last_error_message());
    }
}
