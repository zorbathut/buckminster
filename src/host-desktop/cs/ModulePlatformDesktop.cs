using System;
using Buckminster.Ffi;
using Buckminster.Host.Desktop.Ffi;
using Buckminster.Hosting;
using Buckminster.Rll.Ffi;
using Buckminster.Windowing.Ffi;
// Aliased because both this assembly's and windowing's generated plumbing name a Native class.
using Native = Buckminster.Host.Desktop.Ffi.Native;

namespace Buckminster.Host.Desktop;

// The managed face of this assembly's Rust winit layer (src/host-desktop/rust/platform.rs). Implements core's IPlatformEventSource seam for ModuleEvents, windowing's IPlatformWindowing seam for ModuleWindow, and the RLL's IPlatformRenderSurfaces capability. Inherits the Rust layer's contracts: process singleton, thread-bound to the first-calling thread, error in headless environments.
internal sealed class ModulePlatformDesktop : IModule, IPlatformEventSource, IPlatformWindowing, IPlatformRenderSurfaces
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

    RidWindow IPlatformWindowing.CreateNativeWindow(string title, uint width, uint height)
    {
        return Native.WindowCreate(title, width, height);
    }

    void IPlatformWindowing.DestroyNativeWindow(RidWindow window)
    {
        Native.WindowDestroy(window);
    }

    void IPlatformWindowing.SetNativeWindowTitle(RidWindow window, string title)
    {
        Native.WindowSetTitle(window, title);
    }

    RidSurface IPlatformRenderSurfaces.CreateRenderSurface(RidWindow window, RidDemesne demesne)
    {
        return Native.WindowRenderSurfaceCreate(window, demesne);
    }
}
