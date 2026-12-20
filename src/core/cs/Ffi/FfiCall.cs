using System;
using System.Runtime.ExceptionServices;

namespace Buckminster.Ffi;

// The one error-surfacing path for FFI results, and the one place codes map to fault kinds (FfiCode's doc has the attribution). The stash is taken on every failure, so a sink exception from a failed call's exit-drain is never left for a later CallbackError to misattribute; if the body's error wins the return code, the sink's exception becomes InnerException.
/// <summary>The binding-facing API's error path: what every generated wrapper calls with an export's return code.</summary>
[ApiAudience(ApiAudiences.Binding)]
public static class FfiCall
{
    /// <summary>The exception for malformed data from the engine's own producers, for generated code to throw: an EngineInternalException, whose constructor only the engine calls so fault attribution stays the engine's.</summary>
    public static EngineInternalException Fault(string message)
    {
        return new EngineInternalException(message);
    }

    /// <summary>Returns on FfiCode.Ok; otherwise throws the exception the code maps to, naming `what` (the call that failed) and the native error message.</summary>
    public static void ThrowOnError(FfiCode code, string what)
    {
        if (code == FfiCode.Ok)
        {
            return;
        }
        Exception? stashed = CallbackExceptionStash.Take();
        if (code == FfiCode.CallbackError && stashed != null)
        {
            // The failure is the callback's exception (e.g. the sink threw while the body succeeded); rethrow with its original type and stack.
            ExceptionDispatchInfo.Capture(stashed).Throw();
        }
        string message = $"{what} failed with {code}: {NativeMethods.LastErrorMessage() ?? "(no error message recorded)"}";
        switch (code)
        {
            case FfiCode.InvalidArgument:
                throw new InvalidOperationException(message, stashed);
            case FfiCode.Validation:
                throw new EngineValidationException(message, stashed);
            case FfiCode.External:
                throw new EngineExternalException(message, stashed);
            case FfiCode.Panic:
            case FfiCode.Poisoned:
            // Nothing was stashed, and the generated thunks always stash.
            case FfiCode.CallbackError:
                throw new EngineInternalException(message, stashed);
            default:
                // Native and managed halves disagree on the code set.
                throw new EngineInternalException($"{message} (an FfiCode this assembly does not declare)", stashed);
        }
    }
}
