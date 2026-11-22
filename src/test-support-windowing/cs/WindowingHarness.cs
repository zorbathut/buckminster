using Buckminster.Input.Ffi;
using Buckminster.Windowing.Ffi;

namespace Buckminster.Tests;

// The windowing seams a real host wires, headless: one fake platform module serving both platform seams, as the desktop host's does, a real ModuleEvents, and a real ModuleWindow. Each push becomes the wire record the platform layer would produce and travels the whole production path, delivered on the next pump. Malformed records go through Platform.Source directly.
public sealed class WindowingHarness
{
    // Core's dispatcher is internal, so it stays out of this class's public surface.
    private readonly ModuleEvents events;

    public WindowingHarness()
    {
        Platform = new ModulePlatformFake();
        events = new ModuleEvents(Platform);
        ModuleWindow = new ModuleWindow(events, Platform);
        Modules = new IModule[] { Platform, events, ModuleWindow };
    }

    public ModulePlatformFake Platform { get; }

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
        Platform.Source.Push(new EventWindowResized { Window = window.NativeRid, Width = width, Height = height });
    }

    public void PushCloseRequested(Window window)
    {
        Platform.Source.Push(new EventWindowCloseRequested { Window = window.NativeRid });
    }

    public void PushFocusChanged(Window window, bool focused)
    {
        Platform.Source.Push(new EventWindowFocusChanged { Window = window.NativeRid, Focused = (byte)(focused ? 1 : 0) });
    }

    public void PushKey(Window window, KeyEventData key)
    {
        Platform.Source.Push(new EventKey { Window = window.NativeRid, Keycode = key.Code, Pressed = (byte)(key.Pressed ? 1 : 0), Repeat = (byte)(key.Repeat ? 1 : 0), Modifiers = key.Modifiers });
    }
}
