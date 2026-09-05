using System;
using System.Collections.Generic;
using Buckminster.Ffi;
using Buckminster.Input.Ffi;
using Buckminster.Windowing.Ffi;

namespace Buckminster;

// The window abstraction module (PLAN.md layering: a module that RELIES ON platform-specific modules). With a platform wired, windows are native-backed and this module registers for the window-addressed event families on ModuleEvents -- window-addressed families route through windowing because target/focus resolution is windowing's job, so future per-window families (pointer, text) register here too, while windowless families (gamepad) register from their own modules. Without a platform, windows are virtual and events arrive only by injection -- headless composition for free. Multiple windows are supported structurally; nothing defaults to creating one.
public sealed class ModuleWindow : IModule
{
    private readonly IPlatformWindowing? platform;
    private readonly List<Window> windows = new List<Window>();
    private readonly Dictionary<ulong, Window> byNativeRid = new Dictionary<ulong, Window>();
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
        Window window = new Window(this, nextWindowId, nativeRid, title, width, height);
        nextWindowId += 1;
        windows.Add(window);
        if (nativeRid != 0)
        {
            byNativeRid.Add(nativeRid, window);
        }
        return window;
    }

    // The per-window event entry: the typed handlers below resolve-and-drop unknown windows before calling this, tests and virtual-window compositions call it directly. Note the trace boundary: events injected here bypass ModuleEvents.Dispatch, so they are OUTSIDE any future recorded envelope trace -- fine for tests, but this is not a replay-equivalent entry. Injecting into a destroyed window is a caller bug.
    public void InjectEvent(Window window, in WindowEventData data)
    {
        if (window.IsDestroyed)
        {
            throw new InvalidOperationException($"cannot inject an event into destroyed window {window.Id}");
        }
        window.Dispatch(in data);
    }

    internal void SetWindowTitle(Window window, string title)
    {
        if (window.NativeRid != 0)
        {
            platform!.SetNativeWindowTitle(window.NativeRid, title);
        }
    }

    internal void OnWindowDestroyed(Window window)
    {
        windows.Remove(window);
        if (window.NativeRid != 0)
        {
            byNativeRid.Remove(window.NativeRid);
            platform!.DestroyNativeWindow(window.NativeRid);
        }
    }

    private void OnResized(in EventWindowResized e)
    {
        if (Resolve(e.Window, out Window? window))
        {
            InjectEvent(window, WindowEventData.Resized(e.Width, e.Height));
        }
    }

    private void OnCloseRequested(in EventWindowCloseRequested e)
    {
        if (Resolve(e.Window, out Window? window))
        {
            InjectEvent(window, WindowEventData.CloseRequested());
        }
    }

    private void OnFocusChanged(in EventWindowFocusChanged e)
    {
        if (Resolve(e.Window, out Window? window))
        {
            InjectEvent(window, WindowEventData.FocusChanged(e.Focused != 0));
        }
    }

    private void OnKey(in EventKey e)
    {
        if (Resolve(e.Window, out Window? window))
        {
            // Flag and modifier bits mirror the Rust KEY_FLAG_*/MODIFIER_* constants next to EventKey.
            InjectEvent(window, WindowEventData.Key((KeyCode)e.Keycode, (e.Flags & 1) != 0, (e.Flags & 2) != 0, (KeyModifiers)e.Modifiers));
        }
    }

    private bool Resolve(ulong nativeRid, out Window window)
    {
        if (byNativeRid.TryGetValue(nativeRid, out Window? found))
        {
            window = found;
            return true;
        }
        // Queued native events can outlive an explicit destroy by a pump; written-down drop, never silent.
        Log.Debug($"platform event for unknown native window {nativeRid:x} dropped (destroyed last frame?)");
        window = null!;
        return false;
    }
}
