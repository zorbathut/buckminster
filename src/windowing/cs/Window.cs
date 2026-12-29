using System;
using System.Collections.Generic;
using Buckminster.Host;
using Buckminster.Input;
using Buckminster.Os.Ffi;

namespace Buckminster.Os;

// A window as ModuleWindow manages it, backed by a native window from the platform. Id is the per-module creation-order index, stable across runs where native RIDs are not, so a future recorded trace would key on it. Close is cooperative: CloseRequested is advisory, Destroy is the teardown, and calling Destroy from a CloseRequested handler is the expected idiom. The exception is a lost window (CloseRequested's doc).
//
// An event whose state the window stores passes only the window, and handlers read the new state from it (Resized: Width and Height, ScaleChanged: Scale, SafeAreaChanged: SafeArea, each updated before its event fires); an event carrying state the window does not store passes it as an argument (FocusChanged's bool, the mouse and touch events' payloads). Key and MouseButton do both: they pass their payload, and the window keeps what is held (IsKeyHeld, IsMouseButtonHeld), updated before they fire.
public sealed class Window
{
    private readonly ModuleWindow module;
    // Unidentified is never recorded: several keys or buttons share it, so whether one is held can't be asked.
    private readonly HashSet<KeyCode> keysHeld = new HashSet<KeyCode>();
    private readonly HashSet<MouseButton> mouseButtonsHeld = new HashSet<MouseButton>();
    // Public through WindowFfi.NativeRid.
    internal RidWindow NativeRid { get; }
    // Public through WindowHost.Platform.
    internal IPlatformWindowing Platform
    {
        get { return module.Platform; }
    }

    public uint Id { get; }
    public string Title { get; private set; }
    public uint Width { get; private set; }
    public uint Height { get; private set; }
    /// <summary>The display scale where the window is shown: physical pixels per logical pixel, from the OS's display scaling and, on the web, the page's zoom. Always finite and positive. <see cref="Width"/> and <see cref="Height"/> are physical; divided by this, they are the window's size in logical pixels.</summary>
    public float Scale { get; private set; }
    /// <summary>How far in from each edge, in physical pixels, the system may cover the window with things of its own: a notch or camera, rounded corners, a home indicator, system bars. The window draws under them; what the player must see or touch belongs inside. Zero on desktop.</summary>
    public Insets SafeArea { get; private set; }
    public bool IsDestroyed { get; private set; }
    /// <summary>What the window's text agent was last told: the field being edited, or null when nothing is.</summary>
    public TextInputState? TextInput { get; private set; }
    /// <summary>Whether assistive tech is reading the window, so its semantics writer pushes what it shows (<see cref="WindowHost.Semantics"/>). Both hosts keep it on from a window's start: the web can't tell whether a screen reader runs, and desktop answers its screen reader from the tree it was pushed.</summary>
    public bool SemanticsActive { get; private set; }

    public event Action<Window>? Resized;
    /// <summary>The window's <see cref="Scale"/> changed: it moved to a monitor of another scale, the OS's scaling changed, or the page was zoomed. A size change it causes comes as its own <see cref="Resized"/>: on desktop at once after this, in the same pump, and on the web possibly a frame later.</summary>
    public event Action<Window>? ScaleChanged;
    /// <summary>The window's <see cref="SafeArea"/> changed, as when a phone turns. A size change that comes with it is its own <see cref="Resized"/>, after this.</summary>
    public event Action<Window>? SafeAreaChanged;
    /// <summary>The user asked to close the window. Advisory: the window stays until <see cref="Destroy"/>, so a handler may decline, or destroy it, the usual reply. The exception is a window lost outside the engine (on X11, another client destroying it): its native window is already gone, so after the handlers return the window is destroyed whatever they did.</summary>
    public event Action<Window>? CloseRequested;
    /// <summary>The system's Back on a phone (a button or a gesture): close what is open or go up a screen, and say so with <see cref="BackRequest.Use"/>. Handlers run in the order they were added, and one that finds it already used leaves it alone; when none took it, the app goes to the background on Android, as apps there do, and the game hears of it only as of any suspension (<see cref="Engine.IsSuspended"/>); elsewhere it becomes a <see cref="CloseRequested"/>. A game whose window is bridged to a UI listens to the bridge's instead (<c>UiWindowInput.UnusedBackRequested</c>), which the UI sees first.</summary>
    public event Action<Window, BackRequest>? BackRequested;
    public event Action<Window, KeyEventData>? Key;
    public event Action<Window, TextInsertEventData>? TextInserted;
    public event Action<Window, TextPreeditEventData>? TextPreedit;
    public event Action<Window, TextDeleteEventData>? TextDeleted;
    public event Action<Window, bool>? FocusChanged;
    public event Action<Window, MouseMoveEventData>? MouseMoved;
    public event Action<Window, MouseButtonEventData>? MouseButton;
    public event Action<Window, MouseWheelEventData>? MouseWheel;
    // True when the mouse entered the window, false when it left. While a button pressed in the window is held, the mouse counts as inside wherever it is.
    public event Action<Window, bool>? MouseInsideChanged;
    /// <summary>A finger touching the window. Touch comes only here: a touch makes no mouse events, so a game that supports both listens to both.</summary>
    public event Action<Window, TouchEventData>? Touch;
    /// <summary>Assistive tech started or stopped reading the window, or asked for its whole tree again (<see cref="SemanticsActive"/> says which): whatever it was pushed before is gone, so a writer starts over.</summary>
    public event Action<Window>? SemanticsRestarted;
    /// <summary>Assistive tech asked a node of the window's semantics tree to do something; its writer, a UI bridge, carries it out.</summary>
    public event Action<Window, SemanticActionEventData>? SemanticAction;
    // Fires once from inside Destroy, after the latch and untracking but before native teardown, so attachment owners (a render surface holder) release first: surface-then-window, the order the platform layer documents.
    /// <summary>The window is going: release what hangs on it, such as its render surface. Fires once, whoever destroyed it, before the native window goes, except for a lost window (<see cref="CloseRequested"/>), whose native window is already gone.</summary>
    public event Action<Window>? Destroyed;

    // Private and nested, and not an interface Window implements itself (anyone who could see that interface could cast to the write side), so nobody obtains a controller for a window someone else created. It guards against accident, not a determined caller: Create is internal, so only this assembly and the test assemblies it grants internals to can forge a Window.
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

        public void RaiseScaleChanged(float scale)
        {
            window.RaiseScaleChanged(scale);
        }

        public void RaiseSafeAreaChanged(Insets safeArea)
        {
            window.SafeArea = safeArea;
            window.SafeAreaChanged?.Invoke(window);
        }

        public void RaiseCloseRequested()
        {
            window.RaiseCloseRequested();
        }

        public void RaiseBackRequested()
        {
            window.RaiseBackRequested();
        }

        public void Lose()
        {
            window.Lose();
        }

        public void RaiseFocusChanged(bool focused)
        {
            window.RaiseFocusChanged(focused);
        }

        public void RaiseKey(KeyEventData key)
        {
            window.RaiseKey(key);
        }

        public void RaiseTextInserted(TextInsertEventData insert)
        {
            window.TextInserted?.Invoke(window, insert);
        }

        public void RaiseTextPreedit(TextPreeditEventData preedit)
        {
            window.TextPreedit?.Invoke(window, preedit);
        }

        public void RaiseTextDeleted(TextDeleteEventData delete)
        {
            window.TextDeleted?.Invoke(window, delete);
        }

        public void RaiseMouseMoved(MouseMoveEventData move)
        {
            window.RaiseMouseMoved(move);
        }

        public void RaiseMouseButton(MouseButtonEventData button)
        {
            window.RaiseMouseButton(button);
        }

        public void RaiseMouseWheel(MouseWheelEventData wheel)
        {
            window.RaiseMouseWheel(wheel);
        }

        public void RaiseMouseInsideChanged(bool inside)
        {
            window.RaiseMouseInsideChanged(inside);
        }

        public void RaiseTouch(TouchEventData touch)
        {
            window.Touch?.Invoke(window, touch);
        }

        public void RaiseSemanticsActive(bool active)
        {
            // An activation while active is assistive tech asking for the whole tree again; a repeated deactivation changes nothing.
            if (!active && !window.SemanticsActive)
            {
                return;
            }
            window.SemanticsActive = active;
            window.SemanticsRestarted?.Invoke(window);
        }

        public void RaiseSemanticAction(SemanticActionEventData action)
        {
            window.SemanticAction?.Invoke(window, action);
        }
    }

    // The only way to make a Window, so none exists without its write side handed to its maker.
    internal static Window Create(ModuleWindow module, uint id, string title, NativeWindowCreated created, out IWindowController controller)
    {
        Window window = new Window(module, id, title, created);
        controller = new Controller(window);
        return window;
    }

    private Window(ModuleWindow module, uint id, string title, NativeWindowCreated created)
    {
        this.module = module;
        Id = id;
        NativeRid = created.Window;
        Title = title;
        Width = created.Width;
        Height = created.Height;
        Scale = created.Scale;
        SafeArea = created.SafeArea;
    }

    public void SetTitle(string title)
    {
        ThrowIfDestroyed();
        module.SetWindowTitle(this, title);
        Title = title;
    }

    /// <summary>The platform's clipboard, as this window uses it, or null on a platform without one.</summary>
    public WindowClipboard? Clipboard
    {
        get
        {
            return Platform is IPlatformClipboard clipboard ? new WindowClipboard(clipboard, this) : null;
        }
    }

    // What sim code reads instead of a window's live input.
    private const string SimInput = "a scene node reads its tick's input frame (Node.Input)";

    /// <summary>Whether <paramref name="code"/> is down in this window, as of the last key event it dispatched (true inside its press's <see cref="Key"/> handler). Every press gets its release, a focus loss included, so a key stays held only while the user holds it in this window (ARCHITECTURE "Keyboard" lists what platforms get wrong); one already down when the window gained focus isn't held until it is pressed again. A game whose window is bridged to a UI asks the bridge instead (<c>UiWindowInput.IsKeyHeld</c>), since this also counts the keys the UI took.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="code"/> is <see cref="KeyCode.Unidentified"/>, which several keys share, or not a declared key.</exception>
    /// <exception cref="InvalidOperationException">Asked from sim code (<see cref="SimLockout"/>), which reads its tick's input frame instead.</exception>
    public bool IsKeyHeld(KeyCode code)
    {
        SimLockout.Refuse("Window.IsKeyHeld", SimInput);
        ThrowIfDestroyed();
        if (code == KeyCode.Unidentified || !Enum.IsDefined(code))
        {
            throw new ArgumentOutOfRangeException(nameof(code), code, code == KeyCode.Unidentified ? "Unidentified stands for several keys, so whether it is held can't be asked." : "Not a declared key.");
        }
        return keysHeld.Contains(code);
    }

    /// <summary>Whether <paramref name="button"/> is down in this window, as of the last button event it dispatched, on the terms <see cref="IsKeyHeld"/> gives for keys. A game whose window is bridged to a UI asks the bridge instead (<c>UiWindowInput.IsMouseButtonHeld</c>).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="button"/> is <see cref="Input.MouseButton.Unidentified"/>, which several buttons share, or not a declared button.</exception>
    /// <exception cref="InvalidOperationException">Asked from sim code (<see cref="SimLockout"/>), which reads its tick's input frame instead.</exception>
    public bool IsMouseButtonHeld(MouseButton button)
    {
        SimLockout.Refuse("Window.IsMouseButtonHeld", SimInput);
        ThrowIfDestroyed();
        if (button == Input.MouseButton.Unidentified || !Enum.IsDefined(button))
        {
            throw new ArgumentOutOfRangeException(nameof(button), button, button == Input.MouseButton.Unidentified ? "Unidentified stands for several buttons, so whether it is held can't be asked." : "Not a declared button.");
        }
        return mouseButtonsHeld.Contains(button);
    }

    /// <summary>Tells the window's text agent about the field being edited in it, or that nothing is (null, which turns the IME off, so keys never compose). Latest wins, and an unchanged state costs nothing, so a writer may set it every frame. One writer per window: when a UI bridge is attached, it is the writer.</summary>
    public void SetTextInput(TextInputState? state)
    {
        ThrowIfDestroyed();
        state?.Validate();
        if (state == TextInput)
        {
            return;
        }
        Platform.SetNativeTextInput(NativeRid, state);
        TextInput = state;
    }

    // Idempotent, and legal from this window's own event handlers (dispatch iterates nothing this mutates). The latch precedes Destroyed, so a re-entrant Destroy is a no-op.
    public void Destroy()
    {
        if (IsDestroyed)
        {
            return;
        }
        IsDestroyed = true;
        // Before any handler runs: a Destroyed handler that pumps must not find this window addressable.
        module.OnWindowUntracked(this);
        try
        {
            Destroyed?.Invoke(this);
        }
        finally
        {
            // A throwing handler must not leave the window half-destroyed: native teardown always runs, then the exception surfaces.
            module.OnWindowDestroyed(this);
        }
    }

    private void RaiseResized(uint width, uint height)
    {
        // Size updates before the event fires, so handlers see the new value.
        Width = width;
        Height = height;
        Resized?.Invoke(this);
    }

    private void RaiseScaleChanged(float scale)
    {
        Scale = scale;
        ScaleChanged?.Invoke(this);
    }

    private void RaiseCloseRequested()
    {
        CloseRequested?.Invoke(this);
    }

    private void RaiseBackRequested()
    {
        BackRequest request = new BackRequest();
        BackRequested?.Invoke(this, request);
        // A handler that destroyed the window has answered it, used or not.
        if (request.IsUsed || IsDestroyed)
        {
            return;
        }
        if (Platform is IPlatformBackground background)
        {
            background.EnterBackground();
        }
        else
        {
            RaiseCloseRequested();
        }
    }

    // A throwing handler can't keep a lost window either.
    private void Lose()
    {
        try
        {
            RaiseCloseRequested();
        }
        finally
        {
            Destroy();
        }
    }

    private void RaiseFocusChanged(bool focused)
    {
        FocusChanged?.Invoke(this, focused);
    }

    private void RaiseKey(KeyEventData key)
    {
        if (key.Code != KeyCode.Unidentified)
        {
            if (key.Pressed)
            {
                keysHeld.Add(key.Code);
            }
            else
            {
                keysHeld.Remove(key.Code);
            }
        }
        Key?.Invoke(this, key);
    }

    private void RaiseMouseMoved(MouseMoveEventData move)
    {
        MouseMoved?.Invoke(this, move);
    }

    private void RaiseMouseButton(MouseButtonEventData button)
    {
        if (button.Button != Input.MouseButton.Unidentified)
        {
            if (button.Pressed)
            {
                mouseButtonsHeld.Add(button.Button);
            }
            else
            {
                mouseButtonsHeld.Remove(button.Button);
            }
        }
        MouseButton?.Invoke(this, button);
    }

    private void RaiseMouseWheel(MouseWheelEventData wheel)
    {
        MouseWheel?.Invoke(this, wheel);
    }

    private void RaiseMouseInsideChanged(bool inside)
    {
        MouseInsideChanged?.Invoke(this, inside);
    }

    internal void ThrowIfDestroyed()
    {
        if (IsDestroyed)
        {
            throw new InvalidOperationException($"window {Id} is destroyed");
        }
    }
}
