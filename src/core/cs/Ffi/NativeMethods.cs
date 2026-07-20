using System;
using System.Runtime.InteropServices;

namespace Buckminster.Ffi;

// The hand-written residue of the raw import layer: exactly buckminster_last_error_message (deliberately guard-less -- see the Rust side). Everything #[buckminster_export]-converted, including the Library constant, lives in the generated partial (Generated/NativeMethods.g.cs). Convention unchanged: native snake_case names, FfiCode returns, out-params unspecified on a nonzero return.
internal static partial class NativeMethods
{
    [LibraryImport(Library)]
    private static partial IntPtr buckminster_last_error_message();

    // Null when the last buckminster_* call on this thread succeeded. The native pointer is only valid until the next buckminster_* call on this thread (reading via buckminster_last_error_message itself is non-destructive), so copy to a managed string immediately.
    internal static string? LastErrorMessage()
    {
        return Marshal.PtrToStringUTF8(buckminster_last_error_message());
    }
}
