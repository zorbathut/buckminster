using System;
using System.Collections.Generic;
using System.Text;
using Buckminster.Ffi;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Os.Ffi;

namespace Buckminster.Tests;

// The windowing modules a real host boot-lists, headless: one fake platform module serving both platform seams, as the desktop host's does, a real ModuleEvents, and a real ModuleWindow, which find each other when Boot boots them. Each push becomes the wire record the platform layer would produce and travels the whole production path, delivered on the next pump. Malformed records go through Platform.Source directly.
public sealed class WindowingHarness
{
    private readonly ModuleEvents events;

    /// <summary>The harness over <paramref name="platform"/>, boot-listed as the platform module, or over a plain <see cref="ModulePlatformFake"/> when null. A subclass adds capabilities the plain fake lacks, such as render surfaces (<c>ModulePlatformFakeRendering</c>).</summary>
    public WindowingHarness(ModulePlatformFake? platform = null)
    {
        Platform = platform ?? new ModulePlatformFake();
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

    /// <summary>The windows ModuleWindow holds, in creation order: how a test reaches the windows a game made for itself.</summary>
    public IReadOnlyList<Window> Windows
    {
        get { return ModuleWindow.LiveWindows; }
    }

    // Boot-list order, dependencies first, the way a host lists them.
    public IModule[] Modules { get; }

    // One dispatcher pump without a whole engine pump, so a throwing record doesn't latch the engine.
    public void PumpEvents()
    {
        events.PumpEvents();
    }

    /// <summary>The app leaving the screen or coming back, as a phone or a hidden page tells it (<see cref="Engine.Lifecycle"/>).</summary>
    public void PushLifecycle(LifecycleEvent lifecycleEvent)
    {
        Platform.Source.Push(new EventLifecycle { Event = lifecycleEvent });
    }

    public void PushResized(Window window, uint width, uint height)
    {
        Platform.Source.Push(new EventWindowResized { Window = window.NativeRid, Width = width, Height = height });
    }

    public void PushScaleChanged(Window window, float scale)
    {
        Platform.Source.Push(new EventWindowScaleChanged { Window = window.NativeRid, Scale = scale });
    }

    public void PushSafeAreaChanged(Window window, Insets safeArea)
    {
        Platform.Source.Push(new EventWindowSafeAreaChanged { Window = window.NativeRid, Left = (uint)safeArea.Left, Top = (uint)safeArea.Top, Right = (uint)safeArea.Right, Bottom = (uint)safeArea.Bottom });
    }

    public void PushCloseRequested(Window window)
    {
        Platform.Source.Push(new EventWindowCloseRequested { Window = window.NativeRid });
    }

    public void PushBackRequested(Window window)
    {
        Platform.Source.Push(new EventWindowBackRequested { Window = window.NativeRid });
    }

    public void PushLost(Window window)
    {
        Platform.Source.Push(new EventWindowLost { Window = window.NativeRid });
    }

    public void PushFocusChanged(Window window, bool focused)
    {
        Platform.Source.Push(new EventWindowFocusChanged { Window = window.NativeRid, Focused = focused });
    }

    public void PushKey(Window window, KeyEventData key)
    {
        Platform.Source.Push(new EventKey { Window = window.NativeRid, Keycode = key.Code, Character = (uint)key.Character.Value, Pressed = key.Pressed, Repeat = key.Repeat, Cancelled = key.Cancelled, Modifiers = key.Modifiers });
    }

    public void PushTextInsert(Window window, TextInsertEventData insert)
    {
        Platform.Source.PushTail(new EventTextInsert { Window = window.NativeRid, Session = insert.Session, Kind = insert.Kind }, Encoding.UTF8.GetBytes(insert.Text));
    }

    // The cursor as the wire counts it, UTF-8 bytes into the text.
    public void PushTextPreedit(Window window, TextPreeditEventData preedit)
    {
        uint start = (uint)Encoding.UTF8.GetByteCount(preedit.Text.AsSpan(0, preedit.CursorStart));
        uint end = (uint)Encoding.UTF8.GetByteCount(preedit.Text.AsSpan(0, preedit.CursorEnd));
        Platform.Source.PushTail(new EventTextPreedit { Window = window.NativeRid, Session = preedit.Session, HasCursor = preedit.HasCursor, CursorStart = start, CursorEnd = end }, Encoding.UTF8.GetBytes(preedit.Text));
    }

    public void PushTextDelete(Window window, TextDeleteEventData delete)
    {
        Platform.Source.Push(new EventTextDelete { Window = window.NativeRid, Direction = delete.Direction });
    }

    public void PushMouseMoved(Window window, MouseMoveEventData move)
    {
        Platform.Source.Push(new EventMouseMoved { Window = window.NativeRid, X = move.Position.X, Y = move.Position.Y, Modifiers = move.Modifiers });
    }

    public void PushMouseButton(Window window, MouseButtonEventData button)
    {
        Platform.Source.Push(new EventMouseButton { Window = window.NativeRid, Button = button.Button, Pressed = button.Pressed, Cancelled = button.Cancelled, X = button.Position.X, Y = button.Position.Y, Modifiers = button.Modifiers });
    }

    public void PushMouseWheel(Window window, MouseWheelEventData wheel)
    {
        Platform.Source.Push(new EventMouseWheel { Window = window.NativeRid, DeltaX = wheel.Delta.X, DeltaY = wheel.Delta.Y, X = wheel.Position.X, Y = wheel.Position.Y, Modifiers = wheel.Modifiers });
    }

    public void PushMouseInsideChanged(Window window, bool inside)
    {
        Platform.Source.Push(new EventMouseInsideChanged { Window = window.NativeRid, Inside = inside });
    }

    public void PushTouch(Window window, TouchEventData touch)
    {
        Platform.Source.Push(new EventTouch { Window = window.NativeRid, Contact = touch.Contact, Phase = touch.Phase, Cancelled = touch.Cancelled, X = touch.Position.X, Y = touch.Position.Y });
    }

    public void PushSemanticsActive(Window window, bool active)
    {
        Platform.Source.Push(new EventSemanticsActive { Window = window.NativeRid, Active = active });
    }

    public void PushSemanticAction(Window window, SemanticActionEventData action)
    {
        Platform.Source.PushTail(new EventSemanticAction { Window = window.NativeRid, Node = action.Node, Action = action.Action, Number = action.Number }, Encoding.UTF8.GetBytes(action.Text));
    }
}
