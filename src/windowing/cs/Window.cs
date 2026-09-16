using System;

namespace Buckminster;

// A window as ModuleWindow manages it: platform-backed (native RID set) or virtual (no native backing -- headless tests and the recorded-trace future). Id is the per-module creation-order index, stable across runs where native RIDs are not -- which is why a future recorded trace would key on it; the native RID is a platform detail. Close is cooperative: CloseRequested is advisory and Destroy is the explicit teardown -- calling it from inside a CloseRequested handler is the expected idiom and works.
public sealed class Window
{
    private readonly ModuleWindow module;
    // Untyped for the same reason IPlatformWindowing is: the typed handle lives in the host assembly that exports the windowing functions, and this assembly cannot name it.
    internal ulong NativeRid { get; }

    public uint Id { get; }
    public string Title { get; private set; }
    public uint Width { get; private set; }
    public uint Height { get; private set; }
    public bool IsDestroyed { get; private set; }

    public event Action<Window, uint, uint>? Resized;
    public event Action<Window>? CloseRequested;
    public event Action<Window, KeyEventData>? Key;
    public event Action<Window, bool>? FocusChanged;
    // Fires once, from inside Destroy, after the IsDestroyed latch but before the native teardown: attachment owners (a render surface holder) release what they hung on the window first, so teardown runs surface-then-window -- the order the platform layer documents as correct.
    public event Action<Window>? Destroyed;

    internal Window(ModuleWindow module, uint id, ulong nativeRid, string title, uint width, uint height)
    {
        this.module = module;
        Id = id;
        NativeRid = nativeRid;
        Title = title;
        Width = width;
        Height = height;
    }

    public void SetTitle(string title)
    {
        ThrowIfDestroyed();
        module.SetWindowTitle(this, title);
        Title = title;
    }

    // Idempotent, and legal from inside this window's own event handlers (dispatch targets one window and never iterates a collection this mutates). The latch is set before Destroyed fires, so a handler calling Destroy again is a no-op rather than a recursion.
    public void Destroy()
    {
        if (IsDestroyed)
        {
            return;
        }
        IsDestroyed = true;
        try
        {
            Destroyed?.Invoke(this);
        }
        finally
        {
            // A throwing handler must not leave the window half-destroyed (latched but still tracked, its native backing alive): the module teardown always runs, and the handler's exception surfaces after it.
            module.OnWindowDestroyed(this);
        }
    }

    // Typed event injection, internal by design: the consumers are ModuleWindow's wire handlers and IVT'd tests driving virtual-window compositions -- a public injection story, if one is ever wanted, arrives as its own seam rather than as public methods here. Injecting into a destroyed window is a caller bug (every inject method guards). These feed the C# event path only, never the platform: injecting a resize into a native-backed window desyncs Width/Height from what the OS actually has, and whatever hangs off Resized (a surface reconfigure, say) follows the lie. Injection also bypasses ModuleEvents.Dispatch, so injected events are OUTSIDE any future recorded envelope trace; the replay-equivalent entry is an IPlatformEventSource pushing wire records.
    internal void InjectResized(uint width, uint height)
    {
        ThrowIfDestroyed();
        // The window's own size updates before the event fires, so handlers reading window.Width see the new value.
        Width = width;
        Height = height;
        Resized?.Invoke(this, width, height);
    }

    internal void InjectCloseRequested()
    {
        ThrowIfDestroyed();
        CloseRequested?.Invoke(this);
    }

    internal void InjectFocusChanged(bool focused)
    {
        ThrowIfDestroyed();
        FocusChanged?.Invoke(this, focused);
    }

    internal void InjectKey(KeyEventData key)
    {
        ThrowIfDestroyed();
        Key?.Invoke(this, key);
    }

    private void ThrowIfDestroyed()
    {
        if (IsDestroyed)
        {
            throw new InvalidOperationException($"window {Id} is destroyed");
        }
    }
}
