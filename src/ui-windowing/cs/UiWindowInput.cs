using System;
using Buckminster.Input;
using Buckminster.Os;

namespace Buckminster.Ui;

/// <summary>Feeds a window's input to a surface of a <see cref="UiInput"/>, and raises its own events for what the UI didn't use. Once a window is bridged, the game reads its input from these events, never from the window's own, which also deliver what the UI used. Positions need no converting: the window's device pixels are the surface's pixels. Keys go to the context's primary user (<see cref="UiInput.Key"/>).</summary>
public sealed class UiWindowInput : IDisposable
{
    private bool disposed;

    /// <summary>Bridges <paramref name="window"/> to <paramref name="surface"/> of <paramref name="input"/>; its mouse is the context's <see cref="UiInput.Mouse"/>.</summary>
    public UiWindowInput(UiInput input, UiSurface surface, Window window)
    {
        Input = input;
        Surface = surface;
        Window = window;
        window.MouseMoved += OnMouseMoved;
        window.MouseButton += OnMouseButton;
        window.MouseWheel += OnMouseWheel;
        window.MouseInsideChanged += OnMouseInsideChanged;
        window.Key += OnKey;
    }

    public UiInput Input { get; }

    public UiSurface Surface { get; }

    public Window Window { get; }

    /// <summary>A mouse move the UI didn't use.</summary>
    public event Action<Window, MouseMoveEventData>? UnusedMouseMoved;

    /// <summary>A mouse button the UI didn't use. A press the UI didn't take is the game's until its release, wherever the mouse goes meanwhile.</summary>
    public event Action<Window, MouseButtonEventData>? UnusedMouseButton;

    /// <summary>A wheel turn the UI didn't use.</summary>
    public event Action<Window, MouseWheelEventData>? UnusedMouseWheel;

    /// <summary>The mouse entering or leaving the window, passed on as it is: hover is the UI's, but where the mouse is stays the game's to know too.</summary>
    public event Action<Window, bool>? MouseInsideChanged;

    /// <summary>A key the UI didn't use. A key-down the UI didn't take is the game's until its release, whatever takes focus meanwhile.</summary>
    public event Action<Window, KeyEventData>? UnusedKey;

    /// <summary>Stops forwarding the window's input.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        Window.MouseMoved -= OnMouseMoved;
        Window.MouseButton -= OnMouseButton;
        Window.MouseWheel -= OnMouseWheel;
        Window.MouseInsideChanged -= OnMouseInsideChanged;
        Window.Key -= OnKey;
    }

    private void OnMouseMoved(Window window, MouseMoveEventData move)
    {
        if (Input.PointerMove(Surface, Input.Mouse, move.Position, move.Modifiers) == InputResult.Unused)
        {
            UnusedMouseMoved?.Invoke(window, move);
        }
    }

    private void OnMouseButton(Window window, MouseButtonEventData button)
    {
        if (Input.PointerButton(Surface, Input.Mouse, button.Button, button.Pressed, button.Cancelled, button.Position, button.Modifiers) == InputResult.Unused)
        {
            UnusedMouseButton?.Invoke(window, button);
        }
    }

    private void OnMouseWheel(Window window, MouseWheelEventData wheel)
    {
        if (Input.Wheel(Surface, Input.Mouse, wheel.Delta, wheel.Position, wheel.Modifiers) == InputResult.Unused)
        {
            UnusedMouseWheel?.Invoke(window, wheel);
        }
    }

    private void OnMouseInsideChanged(Window window, bool inside)
    {
        if (!inside)
        {
            Input.PointerExited(Surface, Input.Mouse);
        }
        MouseInsideChanged?.Invoke(window, inside);
    }

    private void OnKey(Window window, KeyEventData key)
    {
        if (Input.Key(Input.PrimaryUser, key) == InputResult.Unused)
        {
            UnusedKey?.Invoke(window, key);
        }
    }
}
