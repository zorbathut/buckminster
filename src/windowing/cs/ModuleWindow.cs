using System;
using System.Collections.Generic;
using System.Text;
using Buckminster.Ffi;
using Buckminster.Host;
using Buckminster.Input;
using Buckminster.Os.Ffi;

namespace Buckminster.Os;

// The window abstraction module (PLAN.md layering: a module that relies on platform-specific modules). Every window is backed by a native window from the boot list's IPlatformWindowing, and this module registers for the window-addressed event families, because target/focus resolution is windowing's job; future per-window families (text) register here too, windowless ones (gamepad) in their own modules. Multiple windows are supported; none is created by default.
public sealed class ModuleWindow : IModule
{
    // Found at Initialize.
    private IPlatformWindowing? platform;
    private readonly List<Window> windows = new List<Window>();
    // The write side of every window, keyed by the handle wire records use. This module is the only holder.
    private readonly Dictionary<RidWindow, IWindowController> byNativeRid = new Dictionary<RidWindow, IWindowController>();
    private uint nextWindowId = 1;

    /// <summary>The window module a host boot-lists beside its platform module; it finds the platform and ModuleEvents at Initialize.</summary>
    public ModuleWindow()
    {
    }

    Type[] IModule.Dependencies
    {
        get { return new[] { typeof(ModuleEvents), typeof(IPlatformWindowing) }; }
    }

    void IModule.Initialize()
    {
        platform = Engine.Module<IPlatformWindowing>();
        ModuleEvents events = Engine.Module<ModuleEvents>();
        events.Register<EventWindowResized>(OnResized);
        events.Register<EventWindowScaleChanged>(OnScaleChanged);
        events.Register<EventWindowSafeAreaChanged>(OnSafeAreaChanged);
        events.Register<EventWindowCloseRequested>(OnCloseRequested);
        events.Register<EventWindowBackRequested>(OnBackRequested);
        events.Register<EventWindowLost>(OnLost);
        events.Register<EventWindowFocusChanged>(OnFocusChanged);
        events.Register<EventKey>(OnKey);
        events.Register<EventTextInsert>(OnTextInsert);
        events.Register<EventTextPreedit>(OnTextPreedit);
        events.Register<EventTextDelete>(OnTextDelete);
        events.Register<EventMouseMoved>(OnMouseMoved);
        events.Register<EventMouseButton>(OnMouseButton);
        events.Register<EventMouseWheel>(OnMouseWheel);
        events.Register<EventMouseInsideChanged>(OnMouseInsideChanged);
        events.Register<EventTouch>(OnTouch);
        events.Register<EventSemanticsActive>(OnSemanticsActive);
        events.Register<EventSemanticAction>(OnSemanticAction);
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

    // For the windowing test harness, which hands a test the windows a game made.
    internal IReadOnlyList<Window> LiveWindows
    {
        get { return windows; }
    }

    /// <summary>Whether this run has windows: false on a headless run, where <see cref="CreateWindow"/> refuses. Fixed for the run.</summary>
    public bool CanCreateWindows
    {
        get { return Platform.CanCreateWindows; }
    }

    internal IPlatformWindowing Platform
    {
        get { return platform ?? throw new InvalidOperationException("ModuleWindow has no platform until the engine initializes it"); }
    }

    /// <summary>Creates a window of <paramref name="width"/> x <paramref name="height"/> in <paramref name="unit"/>; refused on a run with no windows (<see cref="CanCreateWindows"/>). Its <see cref="Window.Width"/>, <see cref="Window.Height"/>, <see cref="Window.Scale"/> and <see cref="Window.SafeArea"/> start as the platform best knew them at creation and may change before its first frame (a Wayland window learns its scale once shown; a web page lays its canvas out to its own CSS), so whatever depends on them follows <see cref="Window.Resized"/>, <see cref="Window.ScaleChanged"/> and <see cref="Window.SafeAreaChanged"/> rather than reading them once.</summary>
    public Window CreateWindow(string title, uint width, uint height, WindowSizeUnit unit)
    {
        NativeWindowCreated created = Platform.CreateNativeWindow(title, width, height, unit);
        Window window = Window.Create(this, nextWindowId, title, created, out IWindowController controller);
        nextWindowId += 1;
        windows.Add(window);
        byNativeRid.Add(created.Window, controller);
        return window;
    }

    internal void SetWindowTitle(Window window, string title)
    {
        Platform.SetNativeWindowTitle(window.NativeRid, title);
    }

    // The two halves of teardown, around the Destroyed event: untrack first so the dying window is unaddressable while handlers run, destroy the native window last so attachment owners release first.
    internal void OnWindowUntracked(Window window)
    {
        windows.Remove(window);
        byNativeRid.Remove(window.NativeRid);
    }

    internal void OnWindowDestroyed(Window window)
    {
        Platform.DestroyNativeWindow(window.NativeRid);
    }

    private void OnResized(in EventWindowResized e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseResized(e.Width, e.Height);
        }
    }

    private void OnScaleChanged(in EventWindowScaleChanged e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseScaleChanged(e.Scale);
        }
    }

    private void OnSafeAreaChanged(in EventWindowSafeAreaChanged e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseSafeAreaChanged(new Insets((int)e.Left, (int)e.Top, (int)e.Right, (int)e.Bottom));
        }
    }

    private void OnCloseRequested(in EventWindowCloseRequested e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseCloseRequested();
        }
    }

    private void OnBackRequested(in EventWindowBackRequested e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseBackRequested();
        }
    }

    private void OnLost(in EventWindowLost e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.Lose();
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
            controller.RaiseKey(new KeyEventData(e.Keycode, new Rune(e.Character), e.Pressed, e.Repeat, e.Cancelled, e.Modifiers));
        }
    }

    private void OnSemanticsActive(in EventSemanticsActive e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseSemanticsActive(e.Active);
        }
    }

    private void OnSemanticAction(in EventSemanticAction e, ReadOnlySpan<byte> tail)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseSemanticAction(new SemanticActionEventData(e.Node, e.Action, e.Number, Encoding.UTF8.GetString(tail)));
        }
    }

    private void OnTextInsert(in EventTextInsert e, ReadOnlySpan<byte> tail)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseTextInserted(new TextInsertEventData(Encoding.UTF8.GetString(tail), e.Kind, e.Session));
        }
    }

    private void OnTextPreedit(in EventTextPreedit e, ReadOnlySpan<byte> tail)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            // The wire's cursor counts UTF-8 bytes, on character boundaries within the text (the producer checks); the text's indices count UTF-16 code units.
            int start = Encoding.UTF8.GetCharCount(tail.Slice(0, (int)e.CursorStart));
            int end = Encoding.UTF8.GetCharCount(tail.Slice(0, (int)e.CursorEnd));
            controller.RaiseTextPreedit(new TextPreeditEventData(Encoding.UTF8.GetString(tail), e.HasCursor, start, end, e.Session));
        }
    }

    private void OnTextDelete(in EventTextDelete e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseTextDeleted(new TextDeleteEventData(e.Direction));
        }
    }

    private void OnMouseMoved(in EventMouseMoved e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseMouseMoved(new MouseMoveEventData(new Vector2F(e.X, e.Y), e.Modifiers));
        }
    }

    private void OnMouseButton(in EventMouseButton e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseMouseButton(new MouseButtonEventData(e.Button, e.Pressed, e.Cancelled, new Vector2F(e.X, e.Y), e.Modifiers));
        }
    }

    private void OnMouseWheel(in EventMouseWheel e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseMouseWheel(new MouseWheelEventData(new Vector2F(e.DeltaX, e.DeltaY), new Vector2F(e.X, e.Y), e.Modifiers));
        }
    }

    private void OnMouseInsideChanged(in EventMouseInsideChanged e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseMouseInsideChanged(e.Inside);
        }
    }

    private void OnTouch(in EventTouch e)
    {
        if (Resolve(e.Window, out IWindowController? controller))
        {
            controller.RaiseTouch(new TouchEventData(e.Contact, e.Phase, e.Cancelled, new Vector2F(e.X, e.Y)));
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
