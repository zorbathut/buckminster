using System.Collections.Generic;

namespace Buckminster.Ffi;

// Userdata registry for FFI callbacks: a callback is an [UnmanagedCallersOnly] static plus a u64 key registered here, which the static resolves to its target object. Process-wide because the thunk arrives with only the key, so the resolver must be reachable from static context. Locked because different demesnes may run concurrently on different threads (PLAN.md); the critical sections are tiny.
internal static class CallbackTable
{
    private static readonly object Gate = new object();
    private static readonly Dictionary<ulong, object> Targets = new Dictionary<ulong, object>();

    // Starts at 1 so key 0 (what a zeroed struct or forgotten field produces) is never valid and Get catches it loudly.
    private static ulong nextKey = 1;

    internal static ulong Register(object target)
    {
        lock (Gate)
        {
            // The counter shares the dictionary's invariant, so one lock scope covers both.
            ulong key = nextKey;
            nextKey += 1;
            Targets.Add(key, target);
            return key;
        }
    }

    internal static object Get(ulong key)
    {
        lock (Gate)
        {
            if (!Targets.TryGetValue(key, out object? target))
            {
                // Only engine code holds keys (Rust's vtable copies and the generated thunks), so a missing one is an engine bug.
                throw new EngineInternalException($"CallbackTable has no entry for key {key} -- stale, unregistered, or never-registered userdata key crossed the FFI.");
            }
            return target;
        }
    }

    internal static void Unregister(ulong key)
    {
        lock (Gate)
        {
            if (!Targets.Remove(key))
            {
                throw new EngineInternalException($"CallbackTable.Unregister: no entry for key {key} -- double-unregister or never-registered key.");
            }
        }
    }
}
