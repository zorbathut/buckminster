using System;

namespace Buckminster.Tests;

// A fake IPlatformWindowing provider (the real one is in host-desktop, which tests can't reference: it would drag pinvoke code into the wasm publishes). Boot-listable because ModuleWindow depends on its provider by type. It hands out handles and nothing else: no window ever exists.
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
        // Nonzero marks the window native-backed; distinct keeps windows separately addressable.
        return nextRid++;
    }

    void IPlatformWindowing.DestroyNativeWindow(ulong window)
    {
    }

    void IPlatformWindowing.SetNativeWindowTitle(ulong window, string title)
    {
    }
}
