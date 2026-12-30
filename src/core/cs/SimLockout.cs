using System;

namespace Buckminster;

/// <summary>Marks sim code running on this thread, during which the engine's live-state services refuse: sim state must follow only from its inputs, so a scene tree's tick, hooks and signal handlers read the input frame they're given, never a window's or a pad's live state. A scene tree holds it while it's busy. Covers the held-key, held-button and pad queries and a renderer's list of what's loaded so far (CLAUDE-scene.md "The lockout").</summary>
public static class SimLockout
{
    // How many lockouts are entered on this thread. Entered and exited within one call (a scope), never carried from one top-level call into the next.
    [ThreadStatic]
    private static int depth;

    /// <summary>Whether sim code is running on this thread.</summary>
    public static bool IsHeld
    {
        get
        {
            return depth > 0;
        }
    }

    /// <summary>Holds the lockout on this thread until the scope is disposed. Scopes nest.</summary>
    public static Scope Enter()
    {
        ++depth;
        return new Scope();
    }

    /// <summary>Throws when sim code is running on this thread, saying that <paramref name="service"/> reads live state and what to read instead.</summary>
    public static void Refuse(string service, string instead)
    {
        if (depth > 0)
        {
            throw new InvalidOperationException($"{service} reads live state, which sim code (a scene tree's tick, hooks and signal handlers) can't: {instead}");
        }
    }

    /// <summary>The scope <see cref="Enter"/> returns; disposing it releases that hold.</summary>
    public sealed class Scope : IDisposable
    {
        private bool disposed;

        internal Scope()
        {
        }

        public void Dispose()
        {
            if (disposed)
            {
                throw new InvalidOperationException("a sim lockout scope was disposed twice");
            }
            disposed = true;
            --depth;
        }
    }
}
