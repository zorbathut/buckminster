using System;
using Buckminster.Input;
using Buckminster.Os;

namespace Buckminster.Ui;

/// <summary>Feeds a window's input to a surface of a <see cref="UiInput"/>, and raises its own events for what the UI didn't use. Once a window is bridged, the game reads its input from these events, never from the window's own, which also deliver what the UI used. Positions need no converting: the window's device pixels are the surface's pixels. Keys and text go to the context's primary user (<see cref="UiInput.Key"/>), whose editing the bridge tells the window's text input about at every <see cref="UiInput.Update"/> (<see cref="Window.SetTextInput"/>). While assistive tech reads the window (<see cref="Window.SemanticsActive"/>) it also pushes the surface's semantics at every update, the nodes that changed, and carries assistive tech's requests to the nodes they name (<see cref="UiInput.Perform"/>). The bridge is the window's one writer of both.</summary>
public sealed class UiWindowInput : IDisposable
{
    private bool disposed;
    // The clipboard this bridge gave the context, to take back when it goes.
    private readonly BridgeClipboard? ownClipboard;
    private readonly UiSemanticsWriter semantics;

    /// <summary>Bridges <paramref name="window"/> to <paramref name="surface"/> of <paramref name="input"/>; its mouse is the context's <see cref="UiInput.Mouse"/>, and each finger touching it is a pointer of its own, so one can hold a control while another presses a button.</summary>
    public UiWindowInput(UiInput input, UiSurface surface, Window window)
    {
        Input = input;
        Surface = surface;
        Window = window;
        window.MouseMoved += OnMouseMoved;
        window.MouseButton += OnMouseButton;
        window.MouseWheel += OnMouseWheel;
        window.MouseInsideChanged += OnMouseInsideChanged;
        window.Touch += OnTouch;
        window.Key += OnKey;
        window.BackRequested += OnBackRequested;
        window.TextInserted += OnTextInserted;
        window.TextPreedit += OnTextPreedit;
        window.TextDeleted += OnTextDeleted;
        window.SemanticsRestarted += OnSemanticsRestarted;
        window.SemanticAction += OnSemanticAction;
        input.Updated += OnUpdated;
        semantics = new UiSemanticsWriter(input, surface, window);
        // The clipboard is the process's, so any bridged window's serves the whole context; the first bridge supplies it.
        if (input.Clipboard == null && window.Clipboard is WindowClipboard clipboard)
        {
            ownClipboard = new BridgeClipboard(clipboard);
            input.Clipboard = ownClipboard;
        }
    }

    private sealed class BridgeClipboard : IUiClipboard
    {
        private readonly WindowClipboard clipboard;

        public BridgeClipboard(WindowClipboard clipboard)
        {
            this.clipboard = clipboard;
        }

        public void Write(string text)
        {
            clipboard.Write(text);
        }

        public void RequestPaste()
        {
            clipboard.RequestPaste();
        }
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

    /// <summary>A touch the UI didn't use. A contact the UI didn't take as it went down is the game's until it comes up, wherever it goes meanwhile, and one it took is the UI's.</summary>
    public event Action<Window, TouchEventData>? UnusedTouch;

    /// <summary>A key the UI didn't use. A key-down the UI didn't take is the game's until its release, whatever takes focus meanwhile.</summary>
    public event Action<Window, KeyEventData>? UnusedKey;

    /// <summary>The system's Back, when the UI had nothing to close: the game takes it with <see cref="BackRequest.Use"/>, or leaves it to what <see cref="Window.BackRequested"/> says becomes of one nobody took.</summary>
    public event Action<Window, BackRequest>? UnusedBackRequested;

    /// <summary>Text the UI didn't use, because nothing was being edited: typed, committed by the IME or pasted, for a game's own text handling (a console opened by a key).</summary>
    public event Action<Window, TextInsertEventData>? UnusedText;

    /// <summary>Whether <paramref name="code"/> is held and the game's: down in the window (<see cref="Window.IsKeyHeld"/>) and not taken by the primary user's UI (<see cref="UiInput.IsKeyTaken"/>), so it agrees with what <see cref="UnusedKey"/> delivered.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="code"/> is <see cref="KeyCode.Unidentified"/> or not a declared key.</exception>
    public bool IsKeyHeld(KeyCode code)
    {
        ThrowIfDisposed();
        return Window.IsKeyHeld(code) && !Input.IsKeyTaken(Input.PrimaryUser, code);
    }

    /// <summary>Whether <paramref name="button"/> is held and the game's: down in the window (<see cref="Window.IsMouseButtonHeld"/>) and not taken by the UI from its mouse (<see cref="UiInput.IsButtonTaken"/>), so it agrees with what <see cref="UnusedMouseButton"/> delivered.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="button"/> is <see cref="MouseButton.Unidentified"/> or not a declared button.</exception>
    public bool IsMouseButtonHeld(MouseButton button)
    {
        ThrowIfDisposed();
        return Window.IsMouseButtonHeld(button) && !Input.IsButtonTaken(Input.Mouse, button);
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(UiWindowInput), "This bridge was disposed; it no longer sees the window's input.");
        }
    }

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
        Window.Touch -= OnTouch;
        Window.Key -= OnKey;
        Window.BackRequested -= OnBackRequested;
        Window.TextInserted -= OnTextInserted;
        Window.TextPreedit -= OnTextPreedit;
        Window.TextDeleted -= OnTextDeleted;
        Window.SemanticsRestarted -= OnSemanticsRestarted;
        Window.SemanticAction -= OnSemanticAction;
        Input.Updated -= OnUpdated;
        if (ownClipboard != null && Input.Clipboard == ownClipboard)
        {
            Input.Clipboard = null;
        }
        if (!Window.IsDestroyed)
        {
            Window.SetTextInput(null);
            semantics.Clear();
        }
        // Nobody else can end them: the next bridge never hears of these contacts. Last, since it is refused while a root is laying out.
        Input.CancelTouches(Surface);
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

    private void OnTouch(Window window, TouchEventData touch)
    {
        if (Input.Touch(Surface, Input.PrimaryUser, touch) == InputResult.Unused)
        {
            UnusedTouch?.Invoke(window, touch);
        }
    }

    private void OnKey(Window window, KeyEventData key)
    {
        if (Input.Key(Input.PrimaryUser, key) == InputResult.Unused)
        {
            UnusedKey?.Invoke(window, key);
        }
    }

    // The primary user's Back, as Escape is by default: pressed and released at once, since the system reports only that it happened.
    private void OnBackRequested(Window window, BackRequest request)
    {
        if (request.IsUsed)
        {
            return;
        }
        InputResult result = Input.Navigate(Input.PrimaryUser, NavAction.Back, NavPhase.Pressed, cancelled: false);
        Input.Navigate(Input.PrimaryUser, NavAction.Back, NavPhase.Released, cancelled: false);
        if (result != InputResult.Unused)
        {
            request.Use();
            return;
        }
        UnusedBackRequested?.Invoke(window, request);
    }

    private void OnTextInserted(Window window, TextInsertEventData text)
    {
        if (Input.TextInsert(Input.PrimaryUser, text) == InputResult.Unused)
        {
            UnusedText?.Invoke(window, text);
        }
    }

    private void OnTextPreedit(Window window, TextPreeditEventData preedit)
    {
        Input.TextPreedit(Input.PrimaryUser, preedit);
    }

    private void OnTextDeleted(Window window, TextDeleteEventData delete)
    {
        Input.TextDelete(Input.PrimaryUser, delete);
    }

    // Only editing on this bridge's surface reaches this window's text input; editing elsewhere is another window's.
    private void OnUpdated(UiInput input)
    {
        if (Window.IsDestroyed)
        {
            return;
        }
        // Semantics first, so on the web the field's element exists, and holds the focus, before the textarea moves into it.
        semantics.Update();
        TextInputState? text = Input.TextInputOf(Input.PrimaryUser);
        bool here = Input.PrimaryUser.Editing is UiNode node && Input.SurfaceOf(node.Root!) == Surface;
        Window.SetTextInput(here ? text : null);
    }

    private void OnSemanticsRestarted(Window window)
    {
        semantics.Restarted();
    }

    private void OnSemanticAction(Window window, SemanticActionEventData action)
    {
        semantics.Act(action);
    }
}
