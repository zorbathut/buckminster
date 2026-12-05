using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices.JavaScript;
using Buckminster.Ffi;
using Buckminster.Host.Web.Ffi;
using Buckminster.Input;
using Buckminster.Os.Ffi;
using Buckminster.Rll.Ffi;
// Aliased because both this assembly's and windowing's generated plumbing name a Native class.
using Native = Buckminster.Host.Web.Ffi.Native;

namespace Buckminster.Host.Web;

// The web platform: windows are page canvases (src/host-web/cs/host.js), registered with this assembly's Rust half (src/host-web/rust/lib.rs) so the RLL can make a surface from a canvas's selector. Implements core's IPlatformEventSource seam for ModuleEvents, windowing's IPlatformWindowing seam for ModuleWindow, and the RLL's IPlatformRenderSurfaces capability. Events: each pump takes what the page queued (resizes, focus changes, keys, the mouse) and pushes it onto this instance's Rust event queue, which Poll drains as event-wire records. A canvas has no close request.
internal sealed partial class ModulePlatformWeb : IModule, IPlatformEventSource, IPlatformWindowing, IPlatformRenderSurfaces
{
    internal const string JsModule = "buckminster-host";

    private readonly Dictionary<RidWindow, string> canvases = new Dictionary<RidWindow, string>();
    // This instance's page state and Rust event queue, from Initialize to Shutdown.
    private JSObject? page;
    private RidWebEvents events;

    public Type[] Dependencies
    {
        get { return Type.EmptyTypes; }
    }

    public void Initialize()
    {
        page = CreatePlatform();
        events = Native.WebEventsCreate();
    }

    // Windows are destroyed by ModuleWindow's Shutdown, which the dependency edge orders first.
    public void Shutdown()
    {
        Native.WebEventsDestroy(events);
        events = default;
        page!.Dispose();
        page = null;
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
    }

    void IPlatformEventSource.Pump()
    {
        foreach (JSObject record in TakeEvents(page!))
        {
            using (record)
            {
                Push(record);
            }
        }
    }

    (uint Written, uint Remaining) IPlatformEventSource.Poll(Span<byte> buffer)
    {
        return Native.WebEventsPoll(events, buffer);
    }

    // One page event record (host.js takeEvents) onto the Rust queue, which translates it. A record for a window destroyed since goes on like any other, for ModuleWindow to drop.
    private void Push(JSObject record)
    {
        RidWindow window = new RidWindow(ulong.Parse(record.GetPropertyAsString("window")!, CultureInfo.InvariantCulture));
        string kind = record.GetPropertyAsString("kind")!;
        switch (kind)
        {
            case "resized":
                Native.WebEventResized(events, window, (uint)record.GetPropertyAsInt32("width"), (uint)record.GetPropertyAsInt32("height"));
                break;
            case "focus":
                Native.WebEventFocusChanged(events, window, record.GetPropertyAsBoolean("focused"));
                break;
            case "key":
                Native.WebEventKey(events, window, record.GetPropertyAsString("code")!, record.GetPropertyAsString("key")!, record.GetPropertyAsBoolean("pressed"), record.GetPropertyAsBoolean("repeat"), Modifiers(record));
                break;
            case "mouse":
                Native.WebEventMouse(events, window, record.GetPropertyAsDouble("x"), record.GetPropertyAsDouble("y"), record.GetPropertyAsDouble("cssWidth"), record.GetPropertyAsDouble("cssHeight"), (uint)record.GetPropertyAsInt32("deviceWidth"), (uint)record.GetPropertyAsInt32("deviceHeight"), record.GetPropertyAsInt32("button"), (uint)record.GetPropertyAsInt32("buttons"), Modifiers(record));
                break;
            case "crossed":
                Native.WebEventMouseCrossed(events, window, record.GetPropertyAsBoolean("over"));
                break;
            case "wheel":
                Native.WebEventMouseWheel(events, window, record.GetPropertyAsDouble("x"), record.GetPropertyAsDouble("y"), record.GetPropertyAsDouble("cssWidth"), record.GetPropertyAsDouble("cssHeight"), (uint)record.GetPropertyAsInt32("deviceWidth"), (uint)record.GetPropertyAsInt32("deviceHeight"), record.GetPropertyAsDouble("deltaX"), record.GetPropertyAsDouble("deltaY"), (uint)record.GetPropertyAsInt32("deltaMode"), Modifiers(record));
                break;
            case "cancel":
                Native.WebEventMouseCancel(events, window);
                break;
            default:
                throw FfiCall.Fault($"host.js queued a page event of unknown kind '{kind}'");
        }
    }

    private static KeyModifiers Modifiers(JSObject record)
    {
        KeyModifiers held = default;
        if (record.GetPropertyAsBoolean("shift"))
        {
            held |= KeyModifiers.Shift;
        }
        if (record.GetPropertyAsBoolean("control"))
        {
            held |= KeyModifiers.Control;
        }
        if (record.GetPropertyAsBoolean("alt"))
        {
            held |= KeyModifiers.Alt;
        }
        if (record.GetPropertyAsBoolean("meta"))
        {
            held |= KeyModifiers.Meta;
        }
        return held;
    }

    RidWindow IPlatformWindowing.CreateNativeWindow(string title, uint width, uint height)
    {
        string id = CreateCanvas((int)width, (int)height);
        SetTitle(title);
        RidWindow window = Native.WebWindowCreate(id);
        canvases.Add(window, id);
        AttachWindow(page!, id, window.Raw.ToString(CultureInfo.InvariantCulture));
        return window;
    }

    void IPlatformWindowing.DestroyNativeWindow(RidWindow window)
    {
        Native.WebWindowDestroy(window);
        RemoveCanvas(page!, canvases[window]);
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

    [JSImport("createPlatform", JsModule)]
    private static partial JSObject CreatePlatform();

    [JSImport("takeEvents", JsModule)]
    [return: JSMarshalAs<JSType.Array<JSType.Object>>]
    private static partial JSObject[] TakeEvents(JSObject platform);

    [JSImport("createCanvas", JsModule)]
    private static partial string CreateCanvas(int width, int height);

    [JSImport("attachWindow", JsModule)]
    private static partial void AttachWindow(JSObject platform, string id, string window);

    [JSImport("removeCanvas", JsModule)]
    private static partial void RemoveCanvas(JSObject platform, string id);

    [JSImport("setTitle", JsModule)]
    private static partial void SetTitle(string title);
}
