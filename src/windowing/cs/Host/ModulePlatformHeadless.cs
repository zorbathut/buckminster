using System;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Os.Ffi;

namespace Buckminster.Host;

// The headless platform's one module, implementing every seam a package module builds on with its natural none: an event source with no events, gamepads that start and stop with none ever connecting, and windowing that has no windows. Windows are refused rather than faked, so a game that needs one fails at its create with what to do, never runs blind.
internal sealed class ModulePlatformHeadless : IModule, IPlatformEventSource, IPlatformWindowing, IPlatformGamepads
{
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

    bool IPlatformWindowing.CanCreateWindows
    {
        get { return false; }
    }

    NativeWindowCreated IPlatformWindowing.CreateNativeWindow(string title, uint width, uint height, WindowSizeUnit unit)
    {
        throw new InvalidOperationException($"can't create the window '{title}': this run is headless, which has no windows; run it windowed, or create windows only when ModuleWindow.CanCreateWindows");
    }

    // It never created a window, so no handle can name one of its windows.
    void IPlatformWindowing.DestroyNativeWindow(RidWindow window)
    {
        throw NoSuchWindow(window);
    }

    void IPlatformWindowing.SetNativeWindowTitle(RidWindow window, string title)
    {
        throw NoSuchWindow(window);
    }

    void IPlatformWindowing.SetNativeTextInput(RidWindow window, TextInputState? state)
    {
        throw NoSuchWindow(window);
    }

    void IPlatformGamepads.StartGamepads()
    {
    }

    void IPlatformGamepads.StopGamepads()
    {
    }

    private static InvalidOperationException NoSuchWindow(RidWindow window)
    {
        return new InvalidOperationException($"native window {window.Raw:x} isn't the headless platform's: it has no windows");
    }
}
