using Buckminster.Ffi;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Os.Ffi;

namespace Buckminster.Tests;

// The windowing modules a real host boot-lists, headless: one fake platform module serving both platform seams, as the desktop host's does, a real ModuleEvents, and a real ModuleWindow, which find each other when Boot boots them. Each push becomes the wire record the platform layer would produce and travels the whole production path, delivered on the next pump. Malformed records go through Platform.Source directly.
public sealed class WindowingHarness
{
    private readonly ModuleEvents events;

    public WindowingHarness()
    {
        Platform = new ModulePlatformFake();
        events = new ModuleEvents();
        ModuleWindow = new ModuleWindow();
        Modules = new IModule[] { Platform, events, ModuleWindow };
    }

    // An engine cycle over Modules, booted, so windows can be created; dispose it to shut the modules down.
    public EngineScope Boot()
    {
        EngineScope scope = new EngineScope(Modules);
        try
        {
            Engine.PumpEvents();
        }
        catch
        {
            scope.Dispose();
            throw;
        }
        return scope;
    }

    public ModulePlatformFake Platform { get; }

    public ModuleWindow ModuleWindow { get; }

    // Boot-list order, dependencies first, the way a host lists them.
    public IModule[] Modules { get; }

    // One dispatcher pump without a whole engine pump, so a throwing record doesn't latch the engine.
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
        Platform.Source.Push(new EventWindowFocusChanged { Window = window.NativeRid, Focused = focused });
    }

    public void PushKey(Window window, KeyEventData key)
    {
        Platform.Source.Push(new EventKey { Window = window.NativeRid, Keycode = key.Code, Pressed = key.Pressed, Repeat = key.Repeat, Modifiers = key.Modifiers });
    }
}
