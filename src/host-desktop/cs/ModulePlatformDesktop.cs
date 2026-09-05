using System;
using Buckminster.Host.Desktop.Ffi;

namespace Buckminster.Host.Desktop;

// The desktop platform module: the thin managed face of this assembly's Rust winit layer (src/host-desktop/rust/platform.rs; platform code is host territory, not core's). Implements core's IPlatformEventSource seam for ModuleEvents and its IPlatformWindowing seam for ModuleWindow. Inherits the Rust layer's contracts: process singleton, thread-bound to the first-calling thread, loud error in headless environments.
public sealed class ModulePlatformDesktop : IModule, IPlatformEventSource, IPlatformWindowing
{
    public Type[] Dependencies
    {
        get { return Type.EmptyTypes; }
    }

    public void Initialize()
    {
        // Fail fast: the first pump builds the event loop (and claims the thread), so a headless environment errors here at init -- loudly, at pump-to-Ready -- instead of at the first window create.
        Native.PlatformPump();
    }

    public void Shutdown()
    {
        // The Rust platform layer has no teardown surface (the process-singleton event loop lives until process exit); windows are destroyed by their owners (ModuleWindow's Shutdown, ordered before this by the dependency edge).
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
    }

    void IPlatformEventSource.Pump()
    {
        Native.PlatformPump();
    }

    (uint Written, uint Remaining) IPlatformEventSource.Poll(Span<byte> buffer)
    {
        return Native.PlatformEventsPoll(buffer);
    }

    // IPlatformWindowing traffics in raw ulong handles, and this is the seam where the type goes back on. It cannot be typed: the interface lives in core, RidWindow is generated into this assembly, and core cannot reference a host.
    ulong IPlatformWindowing.CreateNativeWindow(string title, uint width, uint height)
    {
        return Native.WindowCreate(title, width, height).Raw;
    }

    void IPlatformWindowing.DestroyNativeWindow(ulong window)
    {
        Native.WindowDestroy(new RidWindow(window));
    }

    void IPlatformWindowing.SetNativeWindowTitle(ulong window, string title)
    {
        Native.WindowSetTitle(new RidWindow(window), title);
    }
}
