using System;

namespace Buckminster.Tests;

// A fake window-ops provider for the IPlatformWindowing seam (the real one lives in the host-desktop assembly, which tests can't reference -- it would drag pinvoke-bearing code into the wasm publishes). Boot-listable like the real platform module, because ModuleWindow declares a by-type dependency on its provider. It hands out handles and nothing else: no window ever exists.
public sealed class PlatformWindowingFake : IModule, IPlatformWindowing
{
    private ulong nextRid = 1;

    public Type[] Dependencies
    {
        get { return Type.EmptyTypes; }
    }

    public void Initialize()
    {
    }

    public void Shutdown()
    {
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
    }

    ulong IPlatformWindowing.CreateNativeWindow(string title, uint width, uint height)
    {
        // Distinct nonzero handles: nonzero marks the window native-backed, distinct keeps two windows addressable separately.
        return nextRid++;
    }

    void IPlatformWindowing.DestroyNativeWindow(ulong window)
    {
    }

    void IPlatformWindowing.SetNativeWindowTitle(ulong window, string title)
    {
    }
}
