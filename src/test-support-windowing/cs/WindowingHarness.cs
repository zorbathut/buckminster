using Buckminster.Input.Ffi;
using Buckminster.Windowing.Ffi;

namespace Buckminster.Tests;

// The windowing seams a real host wires, headless: a scripted event source, a real ModuleEvents, a fake platform, and a real ModuleWindow. The desktop host implements both platform seams in one module; here they are two fakes, so nothing depending on their being one object is exercised. Each push becomes the wire record the platform layer would produce and travels the whole production path, delivered on the next pump. Malformed records go through Source directly.
public sealed class WindowingHarness
{
    // Core's dispatcher is internal, so it stays out of this class's public surface.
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

    // One dispatcher pump, for tests that run no engine; under an engine the boot-listed dispatcher pumps itself.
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
