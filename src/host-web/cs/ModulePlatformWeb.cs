using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.JavaScript;
using Buckminster.Ffi;
using Buckminster.Hosting;
using Buckminster.Rll.Ffi;
using Buckminster.Windowing.Ffi;
// Aliased because both this assembly's and windowing's generated plumbing name a Native class.
using Native = Buckminster.Host.Web.Ffi.Native;

namespace Buckminster.Host.Web;

// The web platform: windows are page canvases (src/host-web/cs/host.js), registered with this assembly's Rust half (src/host-web/rust/lib.rs) so the RLL can make a surface from a canvas's selector. Implements core's IPlatformEventSource seam for ModuleEvents, windowing's IPlatformWindowing seam for ModuleWindow, and the RLL's IPlatformRenderSurfaces capability. No events yet: a canvas reports no resizes, input or close requests (PLAN "Web input/event path").
internal sealed partial class ModulePlatformWeb : IModule, IPlatformEventSource, IPlatformWindowing, IPlatformRenderSurfaces
{
    internal const string JsModule = "buckminster-host";

    private readonly Dictionary<RidWindow, string> canvases = new Dictionary<RidWindow, string>();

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

    void IPlatformEventSource.Pump()
    {
    }

    (uint Written, uint Remaining) IPlatformEventSource.Poll(Span<byte> buffer)
    {
        return (0, 0);
    }

    RidWindow IPlatformWindowing.CreateNativeWindow(string title, uint width, uint height)
    {
        string id = CreateCanvas((int)width, (int)height);
        SetTitle(title);
        RidWindow window = Native.WebWindowCreate(id);
        canvases.Add(window, id);
        return window;
    }

    void IPlatformWindowing.DestroyNativeWindow(RidWindow window)
    {
        Native.WebWindowDestroy(window);
        RemoveCanvas(canvases[window]);
        canvases.Remove(window);
    }

    // A page has one title, so it is the last-titled window's.
    void IPlatformWindowing.SetNativeWindowTitle(RidWindow window, string title)
    {
        SetTitle(title);
    }

    RidSurface IPlatformRenderSurfaces.CreateRenderSurface(RidWindow window, RidDemesne demesne)
    {
        return Native.WebWindowRenderSurfaceCreate(window, demesne);
    }

    [JSImport("createCanvas", JsModule)]
    private static partial string CreateCanvas(int width, int height);

    [JSImport("removeCanvas", JsModule)]
    private static partial void RemoveCanvas(string id);

    [JSImport("setTitle", JsModule)]
    private static partial void SetTitle(string title);
}
