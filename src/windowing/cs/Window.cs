using System;

namespace Buckminster;

// A window as ModuleWindow manages it: platform-backed (native RID set) or virtual (no native backing: the create/title/size/destroy surface for platform-less compositions, whose events never fire because nothing can address them). Id is the per-module creation-order index, stable across runs where native RIDs are not -- which is why a future recorded trace would key on it; the native RID is a platform detail. Close is cooperative: CloseRequested is advisory and Destroy is the explicit teardown -- calling it from inside a CloseRequested handler is the expected idiom and works.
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
    // Fires once, from inside Destroy, after the IsDestroyed latch and the module untracking the window but before the native teardown: attachment owners (a render surface holder) release what they hung on the window first, so teardown runs surface-then-window -- the order the platform layer documents as correct.
    public event Action<Window>? Destroyed;

    // Forwards to the private Raise* methods and holds nothing else. Private and nested, so nothing outside Window can construct one, and deliberately NOT an interface Window implements itself -- any assembly that can see the interface could cast its way to the write side. What that buys: nobody obtains a controller for a window someone else created. It guards against accident, not against a determined caller: Create is internal, so an assembly this one trusts can still forge a Window of its own.
    private sealed class Controller : IWindowController
    {
        private readonly Window window;

        public Controller(Window window)
        {
            this.window = window;
        }

        public void RaiseResized(uint width, uint height)
        {
            window.RaiseResized(width, height);
        }

        public void RaiseCloseRequested()
        {
            window.RaiseCloseRequested();
        }

        public void RaiseFocusChanged(bool focused)
        {
            window.RaiseFocusChanged(focused);
        }

        public void RaiseKey(KeyEventData key)
        {
            window.RaiseKey(key);
        }
    }

    // The only way to make a Window, so one cannot exist without its write side having been handed to whoever made it.
    internal static Window Create(ModuleWindow module, uint id, ulong nativeRid, string title, uint width, uint height, out IWindowController controller)
    {
        Window window = new Window(module, id, nativeRid, title, width, height);
        controller = new Controller(window);
        return window;
    }

    private Window(ModuleWindow module, uint id, ulong nativeRid, string title, uint width, uint height)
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
        // Untracked with the latch, before any handler runs: a Destroyed handler that pumps must not find this window still addressable.
        module.OnWindowUntracked(this);
        try
        {
            Destroyed?.Invoke(this);
        }
        finally
        {
            // A throwing handler must not leave the window half-destroyed (latched, its native backing alive): the native teardown always runs, and the handler's exception surfaces after it.
            module.OnWindowDestroyed(this);
        }
    }

    private void RaiseResized(uint width, uint height)
    {
        // The window's own size updates before the event fires, so handlers reading window.Width see the new value.
        Width = width;
        Height = height;
        Resized?.Invoke(this, width, height);
    }

    private void RaiseCloseRequested()
    {
        CloseRequested?.Invoke(this);
    }

    private void RaiseFocusChanged(bool focused)
    {
        FocusChanged?.Invoke(this, focused);
    }

    private void RaiseKey(KeyEventData key)
    {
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
