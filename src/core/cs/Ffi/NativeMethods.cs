using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Buckminster.Ffi;

// The hand-written half of the raw import layer: only buckminster_last_error_message (guard-less, see the Rust side). Everything generated, including Library, is in Generated/NativeMethods.g.cs. Convention: native snake_case names, FfiCode returns, out-params unspecified on nonzero return.
internal static partial class NativeMethods
{
    [LibraryImport(Library)]
    private static unsafe partial byte* buckminster_last_error_message(out nuint len);

    // Null when the last buckminster_* call on this thread succeeded. The bytes are valid only until the next buckminster_* call on this thread (this read excepted), so copy immediately. A message may hold NULs, and an empty one is "", not null.
    internal static unsafe string? LastErrorMessage()
    {
        byte* message = buckminster_last_error_message(out nuint len);
        if (message == null)
        {
            return null;
        }
        return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(message, checked((int)len)));
    }
}
