using System.Collections.Generic;

namespace Buckminster.Ffi;

/// <summary>The userdata registry of generated trait thunks: a callback is an [UnmanagedCallersOnly] static plus a u64 key registered here, which the static resolves to its target object. Binding-facing: generated bindings call it, in any module, and nothing else should.</summary>
// Process-wide because the thunk arrives with only the key, so the resolver must be reachable from static context. Locked because different demesnes may run concurrently on different threads (ARCHITECTURE.md); the critical sections are tiny.
[ApiAudience(ApiAudiences.Binding)]
public static class CallbackTable
{
    private static readonly object Gate = new object();
    private static readonly Dictionary<ulong, object> Targets = new Dictionary<ulong, object>();

    // Starts at 1 so key 0 (what a zeroed struct or forgotten field produces) is never valid and Get catches it loudly.
    private static ulong nextKey = 1;

    /// <summary>Registers a callback's target and returns its key, never 0.</summary>
    public static ulong Register(object target)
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

    /// <summary>The target registered under key; a key that isn't registered is an engine bug and throws.</summary>
    public static object Get(ulong key)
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

    /// <summary>Forgets the target registered under key; a key that isn't registered is an engine bug and throws.</summary>
    public static void Unregister(ulong key)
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
