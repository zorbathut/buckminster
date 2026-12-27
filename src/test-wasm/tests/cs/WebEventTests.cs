using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Ffi;
using Buckminster.Host.Web;
using Buckminster.Os;
using Buckminster.Os.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// What browser-only tests do to the page, as a page script would.
internal static partial class WebPage
{
    private const string Module = "buckminster-web-page-test";

    private const string Script = """
        export function lastCanvasId() { const all = document.querySelectorAll('canvas.buckminster-window'); return all[all.length - 1].id; }
        export function key(id, type, code, key, repeat, shift) { return document.getElementById(id).dispatchEvent(new KeyboardEvent(type, { code, key, repeat, shiftKey: shift, bubbles: true, cancelable: true })); }
        export function focus(id) { document.getElementById(id).focus(); }
        export function blur(id) { document.getElementById(id).blur(); }
        export function addStyle(css) { const style = document.createElement('style'); style.textContent = css; document.head.append(style); return style; }
        export function removeStyle(style) { style.remove(); }
        // Holds this page's animation frames, as the browser does a hidden page's, until they are let go.
        const realFrame = window.requestAnimationFrame;
        let heldFrames = null;
        export function holdFrames(hold) {
            if (hold) {
                heldFrames = [];
                window.requestAnimationFrame = (callback) => heldFrames.push(callback);
            } else if (heldFrames !== null) {
                window.requestAnimationFrame = realFrame;
                heldFrames.forEach((callback) => window.requestAnimationFrame(callback));
                heldFrames = null;
            }
        }
        // The page as the browser leaves it in a background tab; shown again, the document's own properties are back.
        export function setHidden(hidden) {
            if (hidden) {
                Object.defineProperty(document, 'hidden', { configurable: true, get: () => true });
                Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'hidden' });
            } else {
                delete document.hidden;
                delete document.visibilityState;
            }
            document.dispatchEvent(new Event('visibilitychange'));
        }
        export function pixelRatio() { return window.devicePixelRatio || 1; }
        // A resize observation is delivered in the rendering step after the frame's animation callbacks, so two frames see it through.
        export function frames() { return new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))); }
        """;

    // The host's page script and this one.
    public static async Task Import()
    {
        await HostWeb.ImportHostScript();
        await JSHost.ImportAsync(Module, "data:text/javascript;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Script)));
    }

    [JSImport("lastCanvasId", Module)]
    public static partial string LastCanvasId();

    // Dispatches a synthetic key event on a canvas; false when a listener blocked its default action.
    [JSImport("key", Module)]
    public static partial bool Key(string id, string type, string code, string key, bool repeat, bool shift);

    [JSImport("focus", Module)]
    public static partial void Focus(string id);

    [JSImport("blur", Module)]
    public static partial void Blur(string id);

    [JSImport("addStyle", Module)]
    public static partial JSObject AddStyle(string css);

    [JSImport("removeStyle", Module)]
    public static partial void RemoveStyle(JSObject style);

    [JSImport("holdFrames", Module)]
    public static partial void HoldFrames(bool hold);

    [JSImport("setHidden", Module)]
    public static partial void SetHidden(bool hidden);

    [JSImport("pixelRatio", Module)]
    public static partial double PixelRatio();

    [JSImport("frames", Module)]
    public static partial Task Frames();
}

// The web platform's page events end to end, browser only (this directory compiles into the wasm test host alone): DOM events on a window's canvas, through the platform's queue and ModuleEvents, to the Window's events. The events are synthetic (dispatchEvent), so what the browser itself reports for real input is the page smoke's to check (tools/lib/websmoke.py).
[TestFixture]
[RequiresBrowser]
public class WebEventTests
{
    // A window and its canvas's element id, with every event the window raises recorded in order as text, after the pump that delivers creation's own events (its focus) has run and the record cleared.
    private sealed class Recorded
    {
        public readonly Window Window;
        public readonly string Canvas;
        public readonly List<string> Events = new List<string>();

        public Recorded(ModuleWindow moduleWindow, uint width, uint height)
        {
            Window = moduleWindow.CreateWindow("event test", width, height, WindowSizeUnit.Physical);
            Canvas = WebPage.LastCanvasId();
            Window.Key += (_, key) => Events.Add($"key {key.Code} {(key.Pressed ? "down" : "up")}{(key.Repeat ? " repeat" : "")}{(key.Cancelled ? " cancelled" : "")} modifiers={key.Modifiers}");
            Window.FocusChanged += (_, focused) => Events.Add($"focus {focused}");
            Window.Resized += window => Events.Add($"resized {window.Width}x{window.Height}");
            Engine.PumpEvents();
            Events.Clear();
        }
    }

    private static EngineScope Boot(out ModuleWindow moduleWindow, Action<LogRecord>? observe = null)
    {
        moduleWindow = new ModuleWindow();
        EngineScope scope = new EngineScope([new ModulePlatformWeb(), new ModuleEvents(), moduleWindow], observe: observe);
        // Boots the modules, so ModuleWindow has found its platform.
        Engine.PumpEvents();
        return scope;
    }

    [Test]
    public async Task Keys_ReachTheWindowWithCodeRepeatAndModifiers_AndTheirDefaultIsBlocked()
    {
        await WebPage.Import();
        using EngineScope scope = Boot(out ModuleWindow moduleWindow);
        Recorded recorded = new Recorded(moduleWindow, 64, 32);
        Assert.That(WebPage.Key(recorded.Canvas, "keydown", "ShiftLeft", "Shift", false, true), Is.False, "a key's default action is blocked on a window's canvas");
        WebPage.Key(recorded.Canvas, "keydown", "KeyA", "A", false, true);
        WebPage.Key(recorded.Canvas, "keydown", "KeyA", "A", true, true);
        WebPage.Key(recorded.Canvas, "keyup", "KeyA", "A", false, true);
        WebPage.Key(recorded.Canvas, "keyup", "ShiftLeft", "Shift", false, false);
        WebPage.Key(recorded.Canvas, "keydown", "NotAKeyCode", "x", false, false);
        Engine.PumpEvents();
        Assert.That(recorded.Events, Is.EqualTo(new[]
        {
            "key ShiftLeft down modifiers=Shift",
            "key KeyA down modifiers=Shift",
            "key KeyA down repeat modifiers=Shift",
            "key KeyA up modifiers=Shift",
            "key ShiftLeft up modifiers=None",
            "key Unidentified down modifiers=None",
        }));
        recorded.Window.Destroy();
    }

    [Test]
    public async Task HidingThePage_ReleasesInputLosesFocusAndSuspends_AndShowingItUndoesThat()
    {
        await WebPage.Import();
        using EngineScope scope = Boot(out ModuleWindow moduleWindow);
        Recorded recorded = new Recorded(moduleWindow, 64, 32);
        Engine.Lifecycle += e => recorded.Events.Add($"{e}");
        WebPage.Key(recorded.Canvas, "keydown", "KeyA", "a", false, false);
        try
        {
            WebPage.SetHidden(true);
            Engine.PumpEvents();
            Assert.That(recorded.Events, Is.EqualTo(new[] { "key KeyA down modifiers=None", "key KeyA up cancelled modifiers=None", "focus False", "Suspended" }));
            recorded.Events.Clear();
            Engine.PumpEvents();
            Assert.That(recorded.Events, Is.Empty, "a hidden page suspends once");
        }
        finally
        {
            WebPage.SetHidden(false);
        }
        Engine.PumpEvents();
        Assert.That(recorded.Events, Is.EqualTo(new[] { "Resumed", "focus True" }));

        // Hidden and shown again before the engine looks, as during a long frame: it hears of both, with what came after behind them.
        recorded.Events.Clear();
        WebPage.Key(recorded.Canvas, "keydown", "KeyB", "b", false, false);
        WebPage.SetHidden(true);
        WebPage.SetHidden(false);
        WebPage.Key(recorded.Canvas, "keydown", "KeyC", "c", false, false);
        Engine.PumpEvents();
        Assert.That(recorded.Events, Is.EqualTo(new[] { "key KeyB down modifiers=None", "key KeyB up cancelled modifiers=None", "focus False", "Suspended", "Resumed", "focus True", "key KeyC down modifiers=None" }));
        recorded.Window.Destroy();
    }

    // The insets the browser gives a page are CSS's alone (env()), so a style stands in for a notch.
    private static JSObject Notch(int left, int top, int right)
    {
        return WebPage.AddStyle($"[data-edge=left] {{ height: {left}px !important; }} [data-edge=top] {{ height: {top}px !important; }} [data-edge=right] {{ height: {right}px !important; }}");
    }

    // As a phone held sideways is turned right round: the canvas keeps its size, and the insets their sum.
    [Test]
    public async Task ANotchThatChangesSides_MovesTheSafeArea()
    {
        await WebPage.Import();
        using EngineScope scope = Boot(out ModuleWindow moduleWindow);
        JSObject place = WebPage.AddStyle("body { margin: 0; } canvas.buckminster-window { position: fixed; left: 0; top: 0; width: 100%; height: 30px; }");
        JSObject notch = Notch(left: 10, top: 0, right: 0);
        try
        {
            Recorded recorded = new Recorded(moduleWindow, 64, 32);
            await WebPage.Frames();
            Engine.PumpEvents();
            int side = recorded.Window.SafeArea.Left;
            Assert.That(recorded.Window.SafeArea, Is.EqualTo(new Insets(side, 0, 0, 0)));
            Assert.That(side, Is.GreaterThan(0));
            WebPage.RemoveStyle(notch);
            notch = Notch(left: 0, top: 0, right: 10);
            await WebPage.Frames();
            Engine.PumpEvents();
            Assert.That(recorded.Window.SafeArea, Is.EqualTo(new Insets(0, 0, side, 0)));
            recorded.Window.Destroy();
        }
        finally
        {
            WebPage.RemoveStyle(notch);
            WebPage.RemoveStyle(place);
        }
    }

    [Test]
    public async Task ThePagesInsets_AreTheWindowsSafeArea_WhereTheyReachIntoIt()
    {
        await WebPage.Import();
        using EngineScope scope = Boot(out ModuleWindow moduleWindow);
        JSObject place = WebPage.AddStyle("canvas.buckminster-window { position: fixed; left: 6px; top: 0; width: 40px; height: 30px; }");
        JSObject notch = Notch(left: 10, top: 12, right: 5);
        try
        {
            Recorded recorded = new Recorded(moduleWindow, 64, 32);
            await WebPage.Frames();
            Engine.PumpEvents();
            int Pixels(double css)
            {
                return (int)Math.Ceiling(css * WebPage.PixelRatio());
            }
            // The right inset is far from the canvas, and 6 of the left's 10 pixels are beside it.
            Assert.That(recorded.Window.SafeArea, Is.EqualTo(new Insets(Pixels(4), Pixels(12), 0, 0)));
            WebPage.RemoveStyle(notch);
            await WebPage.Frames();
            Engine.PumpEvents();
            Assert.That(recorded.Window.SafeArea, Is.EqualTo(new Insets(0, 0, 0, 0)));
            recorded.Window.Destroy();
        }
        finally
        {
            WebPage.RemoveStyle(notch);
            WebPage.RemoveStyle(place);
        }
    }

    [Test]
    public async Task ManyKeys_ArriveInOrderAcrossSeveralPolls()
    {
        await WebPage.Import();
        using EngineScope scope = Boot(out ModuleWindow moduleWindow);
        Recorded recorded = new Recorded(moduleWindow, 64, 32);
        List<string> expected = new List<string>();
        // 60 records outgrow ModuleEvents' poll buffer several times over.
        for (int i = 0; i < 30; i++)
        {
            string code = $"Digit{i % 10}";
            WebPage.Key(recorded.Canvas, "keydown", code, code[^1..], false, false);
            WebPage.Key(recorded.Canvas, "keyup", code, code[^1..], false, false);
            expected.Add($"key {code} down modifiers=None");
            expected.Add($"key {code} up modifiers=None");
        }
        Engine.PumpEvents();
        Assert.That(recorded.Events, Is.EqualTo(expected));
        recorded.Window.Destroy();
    }

    [Test]
    public async Task PageCss_ResizesTheWindow_InDevicePixels()
    {
        await WebPage.Import();
        using EngineScope scope = Boot(out ModuleWindow moduleWindow);
        Recorded recorded = new Recorded(moduleWindow, 64, 32);
        JSObject style = WebPage.AddStyle(".buckminster-window { width: 50px; height: 20px; }");
        try
        {
            await WebPage.Frames();
            Engine.PumpEvents();
            uint width = (uint)Math.Round(50 * WebPage.PixelRatio());
            uint height = (uint)Math.Round(20 * WebPage.PixelRatio());
            Assert.That(recorded.Events, Is.EqualTo(new[] { $"resized {width}x{height}" }));
            Assert.That((recorded.Window.Width, recorded.Window.Height), Is.EqualTo((width, height)));
        }
        finally
        {
            WebPage.RemoveStyle(style);
            style.Dispose();
        }
        recorded.Window.Destroy();
    }

    // The window's size is the canvas's created size until the page restyles it; nothing about the size is reported at creation.
    [Test]
    public async Task CreatedWindow_ReportsNoResizeAtItsCreatedSize()
    {
        await WebPage.Import();
        using EngineScope scope = Boot(out ModuleWindow moduleWindow);
        // A size the default style shows exactly at any whole pixel ratio.
        uint ratio = (uint)Math.Round(WebPage.PixelRatio());
        Recorded recorded = new Recorded(moduleWindow, 64 * ratio, 32 * ratio);
        await WebPage.Frames();
        Engine.PumpEvents();
        Assert.That(recorded.Events, Is.Empty);
        recorded.Window.Destroy();
    }

    // A browser reports one Shift's release as Shift gone while the other is held; desktop doesn't, and the hosts agree.
    [Test]
    public async Task ReleasingOneOfTwoShifts_KeepsShift()
    {
        await WebPage.Import();
        using EngineScope scope = Boot(out ModuleWindow moduleWindow);
        Recorded recorded = new Recorded(moduleWindow, 64, 32);
        WebPage.Key(recorded.Canvas, "keydown", "ShiftLeft", "Shift", false, true);
        WebPage.Key(recorded.Canvas, "keydown", "ShiftRight", "Shift", false, true);
        WebPage.Key(recorded.Canvas, "keyup", "ShiftLeft", "Shift", false, false);
        WebPage.Key(recorded.Canvas, "keyup", "ShiftRight", "Shift", false, false);
        Engine.PumpEvents();
        Assert.That(recorded.Events, Is.EqualTo(new[]
        {
            "key ShiftLeft down modifiers=Shift",
            "key ShiftRight down modifiers=Shift",
            "key ShiftLeft up modifiers=Shift",
            "key ShiftRight up modifiers=None",
        }));
        recorded.Window.Destroy();
    }

    // As a new window does on desktop.
    [Test]
    public async Task CreatedWindow_TakesFocus()
    {
        await WebPage.Import();
        using EngineScope scope = Boot(out ModuleWindow moduleWindow);
        Window window = moduleWindow.CreateWindow("event test", 64, 32, WindowSizeUnit.Physical);
        List<bool> focus = new List<bool>();
        window.FocusChanged += (_, focused) => focus.Add(focused);
        Engine.PumpEvents();
        Assert.That(focus, Is.EqualTo(new[] { true }));
        window.Destroy();
    }

    [Test]
    public async Task Blur_ReleasesHeldKeys_ThenReportsFocusLost()
    {
        await WebPage.Import();
        using EngineScope scope = Boot(out ModuleWindow moduleWindow);
        Recorded recorded = new Recorded(moduleWindow, 64, 32);
        WebPage.Focus(recorded.Canvas);
        Engine.PumpEvents();
        recorded.Events.Clear();
        WebPage.Key(recorded.Canvas, "keydown", "KeyW", "w", false, false);
        WebPage.Key(recorded.Canvas, "keydown", "ShiftLeft", "Shift", false, true);
        WebPage.Blur(recorded.Canvas);
        // The page judges a blur once the focus move is over (a tick later), so moving between the canvas and its text element is no focus change; a real loss outlasts it.
        await Task.Delay(50);
        WebPage.Focus(recorded.Canvas);
        Engine.PumpEvents();
        Assert.That(recorded.Events, Is.EqualTo(new[]
        {
            "key KeyW down modifiers=None",
            "key ShiftLeft down modifiers=Shift",
            "key KeyW up cancelled modifiers=None",
            "key ShiftLeft up cancelled modifiers=None",
            "focus False",
            "focus True",
        }));
        recorded.Window.Destroy();
    }

    [Test]
    public async Task EventsForADestroyedWindow_AreDroppedWithADebugLine()
    {
        await WebPage.Import();
        List<string> debug = new List<string>();
        using EngineScope scope = Boot(out ModuleWindow moduleWindow, record =>
        {
            if (record.Level == LogLevel.Debug)
            {
                debug.Add(record.Message);
            }
        });
        Recorded recorded = new Recorded(moduleWindow, 64, 32);
        WebPage.Key(recorded.Canvas, "keydown", "KeyQ", "q", false, false);
        recorded.Window.Destroy();
        Engine.PumpEvents();
        Assert.That(recorded.Events, Is.Empty);
        // ModuleWindow's drop, the one place an event for a dead window is dropped.
        Assert.That(debug, Has.Some.Contains($"unknown native window {WindowFfi.NativeRid(recorded.Window).Raw:x}"));
    }

    // Each platform has its own queue, so a page event never outlives its platform into the next one's engine.
    [Test]
    public async Task APlatformsEvents_NeverReachTheNextPlatform()
    {
        await WebPage.Import();
        string first;
        using (EngineScope scope = Boot(out ModuleWindow moduleWindow))
        {
            Recorded recorded = new Recorded(moduleWindow, 64, 32);
            first = recorded.Canvas;
            WebPage.Key(first, "keydown", "KeyZ", "z", false, false);
            // Shut down with the key still queued.
        }
        List<string> debug = new List<string>();
        using (EngineScope scope = Boot(out ModuleWindow moduleWindow, record =>
        {
            if (record.Level == LogLevel.Debug)
            {
                debug.Add(record.Message);
            }
        }))
        {
            Recorded recorded = new Recorded(moduleWindow, 64, 32);
            Engine.PumpEvents();
            Assert.That(recorded.Events, Is.Empty);
            Assert.That(debug, Has.None.Contains("unknown native window"), "the first platform's event reached the second platform's pump");
            recorded.Window.Destroy();
        }
    }
}
