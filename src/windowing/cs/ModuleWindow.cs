using System;
using System.Collections.Generic;
using Buckminster.Input.Ffi;
using Buckminster.Windowing.Ffi;

namespace Buckminster;

// The window abstraction module (PLAN.md layering: a module that RELIES ON platform-specific modules). With a platform wired, windows are native-backed and this module registers for the window-addressed event families on ModuleEvents -- window-addressed families route through windowing because target/focus resolution is windowing's job, so future per-window families (pointer, text) register here too, while windowless families (gamepad) register from their own modules. Without a platform, windows are virtual: they can be created, titled, and destroyed, and their events never fire -- headless composition for free; a test that wants events wires a fake platform. Multiple windows are supported structurally; nothing defaults to creating one.
public sealed class ModuleWindow : IModule
{
    private readonly IPlatformWindowing? platform;
    private readonly List<Window> windows = new List<Window>();
    // The write side of every native-backed window, by the handle wire records address it with. This module is the only holder.
    private readonly Dictionary<ulong, IWindowController> byNativeRid = new Dictionary<ulong, IWindowController>();
    private uint nextWindowId = 1;

    // Two constructors rather than one defaulted parameter because the seam types are internal: the public surface (games and tests build virtual-window compositions) must not name them, while hosts -- IVT'd by this assembly -- wire their platform module through the internal one.
    public ModuleWindow()
    {
    }

    // Known edge, documented rather than machined away: the dependencies below are validated by TYPE, so a platform instance that was never listed in the boot list would pass validation while wired here -- forgetting to list it fails loudly via the missing-dependency error, the wrong-instance case waits for a registry lookup API.
    internal ModuleWindow(ModuleEvents events, IPlatformWindowing platform)
    {
        this.platform = platform;
        // Registered in the constructor, once per instance, so Initialize/Shutdown cycling never double-registers.
        events.Register<EventWindowResized>(OnResized);
        events.Register<EventWindowCloseRequested>(OnCloseRequested);
        events.Register<EventWindowFocusChanged>(OnFocusChanged);
        events.Register<EventKey>(OnKey);
    }

    public Type[] Dependencies
    {
        get { return platform != null ? new[] { typeof(ModuleEvents), platform.GetType() } : Type.EmptyTypes; }
    }

    public void Initialize()
    {
    }

    public void Shutdown()
    {
        // Destroy whatever is still live: an exit queued by anything other than a cooperative close would otherwise leak native windows until process exit. Destroy is idempotent and removes from the list, hence the copy.
        foreach (Window window in windows.ToArray())
        {
            window.Destroy();
        }
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
    }

    public Window CreateWindow(string title, uint width, uint height)
    {
        ulong nativeRid = 0;
        if (platform != null)
        {
            nativeRid = platform.CreateNativeWindow(title, width, height);
        }
        Window window = Window.Create(this, nextWindowId, nativeRid, title, width, height, out IWindowController controller);
        nextWindowId += 1;
        windows.Add(window);
        // A virtual window keeps no controller: wire records address windows by native handle (a platform never hands out zero), so nothing could ever deliver to it.
        if (nativeRid != 0)
        {
            byNativeRid.Add(nativeRid, controller);
        }
        return window;
    }

    internal void SetWindowTitle(Window window, string title)
    {
        if (window.NativeRid != 0)
        {
            platform!.SetNativeWindowTitle(window.NativeRid, title);
        }
    }

    // The two halves of a window's teardown, split around its Destroyed event: tracking goes first so the dying window is unaddressable while handlers run, the native window goes last so attachment owners release what they hung on it first.
    internal void OnWindowUntracked(Window window)
    {
        windows.Remove(window);
        if (window.NativeRid != 0)
        {
            byNativeRid.Remove(window.NativeRid);
        }
    }

    internal void OnWindowDestroyed(Window window)
    {
        if (window.NativeRid != 0)
        {
            platform!.DestroyNativeWindow(window.NativeRid);
        }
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
            controller.RaiseFocusChanged(e.Focused != 0);
        }
    }

    private void OnKey(in EventKey e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseKey(new KeyEventData(e.Keycode, e.Pressed != 0, e.Repeat != 0, e.Modifiers));
        }
    }

    // The one place an event for a dead window is dropped: Destroy untracks the window as it latches, before any handler runs, so a record still queued for it misses here and never reaches a controller.
    private bool Resolve(ulong nativeRid, out IWindowController controller)
    {
        if (byNativeRid.TryGetValue(nativeRid, out IWindowController? found))
        {
            controller = found;
            return true;
        }
        // Queued native events can outlive an explicit destroy by a pump; written-down drop, never silent.
        Log.Debug($"platform event for unknown native window {nativeRid:x} dropped (destroyed last frame?)");
        controller = null!;
        return false;
    }
}
