using System;

namespace Buckminster.Ffi;

/// <summary>Where a generated trait thunk's catch puts its exception before returning nonzero, for the FFI call that invoked the callback to rethrow. Binding-facing: generated bindings call it, in any module, and nothing else should.</summary>
// The C# half of surfacing callback failures across the FFI (ARCHITECTURE.md, FFI section): Rust turns the nonzero return into CallbackError, and the caller takes the stash and rethrows. Per-thread like Rust's LAST_ERROR; take-semantics so a stale exception is never misattributed to a later failure.
[ApiAudience(ApiAudiences.Binding)]
public static class CallbackExceptionStash
{
    [ThreadStatic]
    private static Exception? stashed;

    /// <summary>Holds exception for this thread's enclosing FFI call to rethrow.</summary>
    public static void Stash(Exception exception)
    {
        stashed = exception;
    }

    // Null when nothing was stashed. After a CallbackError that is an engine bug, since the generated thunks stash before every nonzero return; FfiCall reports it as internal.
    internal static Exception? Take()
    {
        Exception? taken = stashed;
        stashed = null;
        return taken;
    }
}
