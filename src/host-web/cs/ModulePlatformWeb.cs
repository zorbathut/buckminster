using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices.JavaScript;
using System.Text;
using Buckminster.Ffi;
using Buckminster.Host.Web.Ffi;
using Buckminster.Input;
using Buckminster.Input.Ffi;
using Buckminster.Os;
using Buckminster.Os.Ffi;
using Buckminster.Rll.Ffi;
// Aliased because both this assembly's and windowing's generated plumbing name a Native class.
using Native = Buckminster.Host.Web.Ffi.Native;

namespace Buckminster.Host.Web;

// The web platform: windows are page canvases (src/host-web/cs/host.js), registered with this assembly's Rust half (src/host-web/rust/lib.rs) so the RLL can make a surface from a canvas's selector. Implements core's IPlatformEventSource seam for ModuleEvents, windowing's IPlatformWindowing seam for ModuleWindow, the RLL's IPlatformRenderSurfaces capability, the clipboard, assistive tech through the page's accessibility mirror (IPlatformSemantics), which is always on, and the page's gamepads (IPlatformGamepads), sampled on its animation frames while the gamepad module has them started. Events: each pump takes what the page queued (resizes, focus changes, keys, text, the mouse) and pushes it onto this instance's Rust event queue, which Poll drains as event-wire records. A canvas has no close request.
internal sealed partial class ModulePlatformWeb : IModule, IPlatformEventSource, IPlatformWindowing, IPlatformRenderSurfaces, IPlatformClipboard, IPlatformSemantics, IPlatformGamepads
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
        DestroyPlatform(page!);
        page!.Dispose();
        page = null;
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
    }

    // What the page queued since the last pump, onto the Rust queue in one call, which translates it. A record for a window destroyed since goes on like any other, for ModuleWindow to drop.
    void IPlatformEventSource.Pump()
    {
        Native.WebEventsPush(events, TakeEvents(page!));
    }

    (uint Written, uint Remaining) IPlatformEventSource.Poll(Span<byte> buffer)
    {
        return Native.WebEventsPoll(events, buffer);
    }

    bool IPlatformWindowing.CanCreateWindows
    {
        get { return true; }
    }

    // The canvas's backing store is the window's size in device pixels and its default CSS size the same in CSS pixels, so a logical size is the CSS size and a physical one the backing store. The page's own CSS may then show it at another size, which its first resize reports.
    NativeWindowCreated IPlatformWindowing.CreateNativeWindow(string title, uint width, uint height, WindowSizeUnit unit)
    {
        // Asked first, on its own: it refuses a call from the wrong thread before the page makes a canvas no window would own. A JS number, which a wasm32 pthread pointer fits exactly.
        double thread = Native.WebPlatformCanvasThread();
        double ratio = DevicePixelRatio();
        (uint deviceWidth, uint deviceHeight, double cssWidth, double cssHeight) = unit switch
        {
            // Rounded half away from zero, as winit rounds a logical size on desktop.
            WindowSizeUnit.Logical => ((uint)Math.Round(width * ratio, MidpointRounding.AwayFromZero), (uint)Math.Round(height * ratio, MidpointRounding.AwayFromZero), (double)width, (double)height),
            WindowSizeUnit.Physical => (width, height, width / ratio, height / ratio),
            _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "not a window size unit"),
        };
        string id = CreateCanvas(page!, (int)deviceWidth, (int)deviceHeight, cssWidth, cssHeight, thread);
        SetTitle(title);
        RidWindow window = Native.WebWindowCreate(id);
        canvases.Add(window, id);
        Native.WebEventsWindowCreated(events, window, deviceWidth, deviceHeight, (float)ratio);
        AttachWindow(page!, id, window.Raw.ToString(CultureInfo.InvariantCulture));
        return new NativeWindowCreated(window, deviceWidth, deviceHeight, (float)ratio, default);
    }

    void IPlatformWindowing.DestroyNativeWindow(RidWindow window)
    {
        Native.WebWindowDestroy(window);
        Native.WebEventsWindowDestroyed(events, window);
        RemoveCanvas(page!, canvases[window]);
        canvases.Remove(window);
    }

    // A page has one title, so it is the last-titled window's.
    void IPlatformWindowing.SetNativeWindowTitle(RidWindow window, string title)
    {
        SetTitle(title);
    }

    // The page's text agent mirrors the field; the session crosses as a decimal string, since it is 64 bits.
    void IPlatformWindowing.SetNativeTextInput(RidWindow window, TextInputState? state)
    {
        TextInputState input = state.GetValueOrDefault();
        SetTextInput(page!, canvases[window], state.HasValue, input.Session.ToString(CultureInfo.InvariantCulture), input.Value ?? "", input.SelectionStart, input.SelectionEnd, input.Caret.Min.X, input.Caret.Min.Y, input.Caret.Max.Y - input.Caret.Min.Y);
    }

    // The update crosses to the page as one string, which this assembly's Rust half writes (web_semantics_encode) so the page's form has one writer.
    void IPlatformSemantics.PushSemantics(RidWindow window, SemanticUpdate update)
    {
        byte[] buffer = new byte[4096];
        int length = checked((int)Native.WebSemanticsEncode(update, buffer));
        if (length > buffer.Length)
        {
            buffer = new byte[length];
            Native.WebSemanticsEncode(update, buffer);
        }
        ApplySemantics(page!, canvases[window], Encoding.UTF8.GetString(buffer, 0, length));
    }

    void IPlatformGamepads.StartGamepads()
    {
        Native.WebEventsGamepads(events, true);
        SetGamepads(page!, true);
    }

    void IPlatformGamepads.StopGamepads()
    {
        SetGamepads(page!, false);
        Native.WebEventsGamepads(events, false);
    }

    void IPlatformClipboard.WriteClipboard(string text)
    {
        WriteClipboard(text);
    }

    // A page can't read the clipboard outside a paste gesture without a permission prompt, so the page lets the browser's paste chord through to its text element, which reports the paste itself.
    void IPlatformClipboard.RequestPaste(RidWindow window)
    {
    }

    RidSurface IPlatformRenderSurfaces.CreateRenderSurface(RidWindow window, RidDemesne demesne)
    {
        return Native.WebWindowRenderSurfaceCreate(window, demesne);
    }

    [JSImport("createPlatform", JsModule)]
    private static partial JSObject CreatePlatform();

    [JSImport("destroyPlatform", JsModule)]
    private static partial void DestroyPlatform(JSObject platform);

    [JSImport("takeEvents", JsModule)]
    private static partial string TakeEvents(JSObject platform);

    [JSImport("createCanvas", JsModule)]
    private static partial string CreateCanvas(JSObject platform, int width, int height, double cssWidth, double cssHeight, double thread);

    [JSImport("pageDevicePixelRatio", JsModule)]
    private static partial double DevicePixelRatio();

    [JSImport("attachWindow", JsModule)]
    private static partial void AttachWindow(JSObject platform, string id, string window);

    [JSImport("removeCanvas", JsModule)]
    private static partial void RemoveCanvas(JSObject platform, string id);

    [JSImport("setGamepads", JsModule)]
    private static partial void SetGamepads(JSObject platform, bool started);

    [JSImport("setTitle", JsModule)]
    private static partial void SetTitle(string title);

    [JSImport("setTextInput", JsModule)]
    private static partial void SetTextInput(JSObject platform, string id, bool active, string session, string value, int selectionStart, int selectionEnd, double caretX, double caretY, double caretHeight);

    [JSImport("applySemantics", JsModule)]
    private static partial void ApplySemantics(JSObject platform, string id, string update);

    [JSImport("writeClipboard", JsModule)]
    private static partial void WriteClipboard(string text);
}
