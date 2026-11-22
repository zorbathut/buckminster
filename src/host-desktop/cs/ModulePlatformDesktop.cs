using System;
using Buckminster.Host.Desktop.Ffi;

namespace Buckminster.Host.Desktop;

// The managed face of this assembly's Rust winit layer (src/host-desktop/rust/platform.rs). Implements core's IPlatformEventSource seam for ModuleEvents and windowing's IPlatformWindowing seam for ModuleWindow. Inherits the Rust layer's contracts: process singleton, thread-bound to the first-calling thread, error in headless environments.
internal sealed class ModulePlatformDesktop : IModule, IPlatformEventSource, IPlatformWindowing
{
    public Type[] Dependencies
    {
        get { return Type.EmptyTypes; }
    }

    public void Initialize()
    {
        // The first pump builds the event loop and claims the thread, so a headless environment fails here rather than at the first window create.
        Native.PlatformPump();
    }

    public void Shutdown()
    {
        // The event loop lives until process exit; windows are destroyed by ModuleWindow's Shutdown, which the dependency edge orders first.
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

    // Raw ulong handles regain their type here. The interface can't be typed: it lives in windowing, RidWindow is generated into this assembly, and core cannot reference a host.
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
