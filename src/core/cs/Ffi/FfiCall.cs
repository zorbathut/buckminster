using System;
using System.Runtime.ExceptionServices;

namespace Buckminster.Ffi;

// The one error-surfacing path for FFI results. The stash is taken on every failure, so a sink exception from a failed call's exit-drain is never left for a later CallbackError to misattribute; if the body's error wins the return code, the sink's exception becomes InnerException.
internal static class FfiCall
{
    internal static void ThrowOnError(FfiCode code, string what)
    {
        if (code == FfiCode.Ok)
        {
            return;
        }
        Exception? stashed = CallbackExceptionStash.Take();
        if (code == FfiCode.CallbackError && stashed != null)
        {
            // The failure is the callback's exception (e.g. the sink threw while the body succeeded); rethrow with its original stack.
            ExceptionDispatchInfo.Capture(stashed).Throw();
        }
        string message = NativeMethods.LastErrorMessage() ?? "(no error message recorded)";
        throw new InvalidOperationException($"{what} failed with {code}: {message}", stashed);
    }
}
