using System;
using System.Collections.Generic;
using Buckminster.Windowing.Ffi;

namespace Buckminster;

// The window abstraction module (PLAN.md layering: a module that relies on platform-specific modules). Every window is backed by a native window from the wired platform, and this module registers for the window-addressed event families, because target/focus resolution is windowing's job; future per-window families (pointer, text) register here too, windowless ones (gamepad) in their own modules. Multiple windows are supported; none is created by default.
public sealed class ModuleWindow : IModule
{
    private readonly IPlatformWindowing platform;
    private readonly List<Window> windows = new List<Window>();
    // The write side of every window, keyed by the handle wire records use. This module is the only holder.
    private readonly Dictionary<RidWindow, IWindowController> byNativeRid = new Dictionary<RidWindow, IWindowController>();
    private uint nextWindowId = 1;

    // Known edge: dependencies are validated by type, so a wired platform instance that isn't the one in the boot list passes validation (an unlisted type still fails loudly). The wrong-instance case waits for a registry lookup API.
    internal ModuleWindow(ModuleEvents events, IPlatformWindowing platform)
    {
        this.platform = platform;
        // In the constructor, once per instance, so Initialize/Shutdown cycling never double-registers.
        events.Register<EventWindowResized>(OnResized);
        events.Register<EventWindowCloseRequested>(OnCloseRequested);
        events.Register<EventWindowFocusChanged>(OnFocusChanged);
        events.Register<EventKey>(OnKey);
    }

    Type[] IModule.Dependencies
    {
        get { return new[] { typeof(ModuleEvents), platform.GetType() }; }
    }

    void IModule.Initialize()
    {
    }

    void IModule.Shutdown()
    {
        // An exit without a cooperative close would otherwise leak native windows until process exit. Destroy removes from the list, hence the copy.
        foreach (Window window in windows.ToArray())
        {
            window.Destroy();
        }
    }

    void IModule.PumpEvents()
    {
    }

    void IModule.Tick(double dt)
    {
    }

    internal IPlatformWindowing Platform
    {
        get { return platform; }
    }

    public Window CreateWindow(string title, uint width, uint height)
    {
        RidWindow nativeRid = platform.CreateNativeWindow(title, width, height);
        Window window = Window.Create(this, nextWindowId, nativeRid, title, width, height, out IWindowController controller);
        nextWindowId += 1;
        windows.Add(window);
        byNativeRid.Add(nativeRid, controller);
        return window;
    }

    internal void SetWindowTitle(Window window, string title)
    {
        platform.SetNativeWindowTitle(window.NativeRid, title);
    }

    // The two halves of teardown, around the Destroyed event: untrack first so the dying window is unaddressable while handlers run, destroy the native window last so attachment owners release first.
    internal void OnWindowUntracked(Window window)
    {
        windows.Remove(window);
        byNativeRid.Remove(window.NativeRid);
    }

    internal void OnWindowDestroyed(Window window)
    {
        platform.DestroyNativeWindow(window.NativeRid);
    }

    private void OnResized(in EventWindowResized e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseResized(e.Width, e.Height);
        }
    }

    private void OnCloseRequested(in EventWindowCloseRequested e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseCloseRequested();
        }
    }

    private void OnFocusChanged(in EventWindowFocusChanged e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseFocusChanged(e.Focused);
        }
    }

    private void OnKey(in EventKey e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseKey(new KeyEventData(e.Keycode, e.Pressed, e.Repeat, e.Modifiers));
        }
    }

    // The one place an event for a dead window is dropped: Destroy untracks the window before any handler runs, so a still-queued record misses here.
    private bool Resolve(RidWindow nativeRid, out IWindowController controller)
    {
        if (byNativeRid.TryGetValue(nativeRid, out IWindowController? found))
        {
            controller = found;
            return true;
        }
        // Queued native events can outlive a destroy by a pump; logged, never silent.
        Log.Debug($"platform event for unknown native window {nativeRid.Raw:x} dropped (destroyed last frame?)");
        controller = null!;
        return false;
    }
}
