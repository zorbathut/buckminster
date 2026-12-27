using System;
using Buckminster.Ffi;
using Buckminster.Host.Desktop.Ffi;
using Buckminster.Input;
using Buckminster.Input.Ffi;
using Buckminster.Os;
using Buckminster.Os.Ffi;
using Buckminster.Rll.Ffi;
// Aliased because both this assembly's and windowing's generated plumbing name a Native class.
using Native = Buckminster.Host.Desktop.Ffi.Native;

namespace Buckminster.Host.Desktop;

// The managed face of this assembly's Rust winit layer (src/host-desktop/rust/platform.rs). Implements core's IPlatformEventSource seam for ModuleEvents, windowing's IPlatformWindowing seam for ModuleWindow, the RLL's IPlatformRenderSurfaces capability, the clipboard and assistive-tech (AccessKit) capabilities, and the gamepads (gilrs) the gamepad module starts. Inherits the Rust layer's contracts: process singleton, thread-bound to the first-calling thread, error in headless environments.
internal sealed class ModulePlatformDesktop : IModule, IPlatformEventSource, IPlatformWindowing, IPlatformRenderSurfaces, IPlatformClipboard, IPlatformSemantics, IPlatformGamepads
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

    bool IPlatformWindowing.CanCreateWindows
    {
        get { return true; }
    }

    NativeWindowCreated IPlatformWindowing.CreateNativeWindow(string title, uint width, uint height, WindowSizeUnit unit)
    {
        (RidWindow window, uint actualWidth, uint actualHeight, float scale) = Native.WindowCreate(title, width, height, unit);
        return new NativeWindowCreated(window, actualWidth, actualHeight, scale, default);
    }

    void IPlatformWindowing.DestroyNativeWindow(RidWindow window)
    {
        Native.WindowDestroy(window);
    }

    void IPlatformWindowing.SetNativeWindowTitle(RidWindow window, string title)
    {
        Native.WindowSetTitle(window, title);
    }

    void IPlatformWindowing.SetNativeTextInput(RidWindow window, TextInputState? state)
    {
        // Desktop's IME takes no surrounding text yet, so only the session and the caret cross.
        Rect2F caret = state.GetValueOrDefault().Caret;
        Native.WindowSetTextInput(window, state.GetValueOrDefault().Session, caret.Min.X, caret.Min.Y, caret.Max.X - caret.Min.X, caret.Max.Y - caret.Min.Y);
    }

    void IPlatformSemantics.PushSemantics(RidWindow window, SemanticUpdate update)
    {
        Native.WindowSetSemantics(window, update);
    }

    void IPlatformGamepads.StartGamepads()
    {
        Native.PlatformGamepads(true);
    }

    void IPlatformGamepads.StopGamepads()
    {
        Native.PlatformGamepads(false);
    }

    void IPlatformClipboard.WriteClipboard(string text)
    {
        Native.PlatformClipboardWrite(text);
    }

    void IPlatformClipboard.RequestPaste(RidWindow window)
    {
        Native.PlatformClipboardRequestPaste(window);
    }

    RidSurface IPlatformRenderSurfaces.CreateRenderSurface(RidWindow window, RidDemesne demesne)
    {
        return Native.WindowRenderSurfaceCreate(window, demesne);
    }
}
