using System;

namespace Buckminster.Ffi;

// The C# half of surfacing callback failures across the FFI (ARCHITECTURE.md, FFI section): a callback's catch stashes its exception and returns nonzero, Rust returns CallbackError, and the caller takes the stash and rethrows. Per-thread like Rust's LAST_ERROR; take-semantics so a stale exception is never misattributed to a later failure.
internal static class CallbackExceptionStash
{
    [ThreadStatic]
    private static Exception? stashed;

    internal static void Stash(Exception exception)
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
