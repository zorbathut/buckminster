using Buckminster.Input.Ffi;
using Buckminster.Windowing.Ffi;

namespace Buckminster.Tests;

// The seams a real host wires for windowing, headless: a scripted event source, a real ModuleEvents over it, a fake window-ops platform, and a real ModuleWindow over both. (The desktop host implements both platform seams from one module; here they are two independent fakes, so nothing that depends on their being one object is exercised.) A test boots Modules (or calls PumpEvents by hand) and pushes platform events at windows in public vocabulary; each push becomes the wire record the platform layer would have produced, so it travels the whole production path -- ModuleEvents, ModuleWindow's handlers, the Window's events -- and, like production, nothing is delivered until the next pump. Malformed records go through Source directly.
public sealed class WindowingHarness
{
    // Core's dispatcher is internal, so it never appears in this class's public surface: tests outside an engine drive it through PumpEvents below.
    private readonly ModuleEvents events;

    public WindowingHarness()
    {
        Source = new EventSourceFake();
        events = new ModuleEvents(Source);
        Platform = new PlatformWindowingFake();
        ModuleWindow = new ModuleWindow(events, Platform);
        Modules = new IModule[] { Source, events, Platform, ModuleWindow };
    }

    public EventSourceFake Source { get; }

    public PlatformWindowingFake Platform { get; }

    public ModuleWindow ModuleWindow { get; }

    // Boot-list order, dependencies first, the way a host lists them.
    public IModule[] Modules { get; }

    // One dispatcher pump, for tests that run no engine: drains Source and delivers. Under an engine the boot-listed dispatcher pumps itself.
    public void PumpEvents()
    {
        events.PumpEvents();
    }

    public void PushResized(Window window, uint width, uint height)
    {
        Source.Push(EventWindowResized.BuckminsterTypeId, new EventWindowResized { Window = window.NativeRid, Width = width, Height = height });
    }

    public void PushCloseRequested(Window window)
    {
        Source.Push(EventWindowCloseRequested.BuckminsterTypeId, new EventWindowCloseRequested { Window = window.NativeRid });
    }

    public void PushFocusChanged(Window window, bool focused)
    {
        Source.Push(EventWindowFocusChanged.BuckminsterTypeId, new EventWindowFocusChanged { Window = window.NativeRid, Focused = (byte)(focused ? 1 : 0) });
    }

    public void PushKey(Window window, KeyEventData key)
    {
        Source.Push(EventKey.BuckminsterTypeId, new EventKey { Window = window.NativeRid, Keycode = key.Code, Pressed = (byte)(key.Pressed ? 1 : 0), Repeat = (byte)(key.Repeat ? 1 : 0), Modifiers = key.Modifiers });
    }
}
