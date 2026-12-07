namespace Buckminster.Input;

/// <summary>Where the mouse moved to: device pixels from the window's client-area top-left, the unit <c>Window.Width</c> and <c>Window.Height</c> use. It is outside the window only while a button pressed in it is held.</summary>
public readonly struct MouseMoveEventData
{
    public Vector2F Position { get; }
    /// <summary>The modifier keys held, as the platform reports them.</summary>
    public KeyModifiers Modifiers { get; }

    public MouseMoveEventData(Vector2F position, KeyModifiers modifiers)
    {
        Position = position;
        Modifiers = modifiers;
    }
}

/// <summary>A mouse button going down or up. Every press gets exactly one release, in the window it went down in: a window losing focus, or the browser cancelling the pointer, releases what's still held, marked <see cref="Cancelled"/> and with no modifiers.</summary>
public readonly struct MouseButtonEventData
{
    public MouseButton Button { get; }
    public bool Pressed { get; }
    /// <summary>True for a release the user didn't make (focus loss, a cancelled pointer). Input that acts on a release, such as a button's click, should treat it as a cancel.</summary>
    public bool Cancelled { get; }
    /// <summary>Where the mouse was: device pixels from the window's client-area top-left, as a move reports it.</summary>
    public Vector2F Position { get; }
    public KeyModifiers Modifiers { get; }

    public MouseButtonEventData(MouseButton button, bool pressed, bool cancelled, Vector2F position, KeyModifiers modifiers)
    {
        Button = button;
        Pressed = pressed;
        Cancelled = cancelled;
        Position = position;
        Modifiers = modifiers;
    }
}

/// <summary>A mouse wheel turn, in notches (a fraction for a smooth-scrolling device). A positive <c>Delta.Y</c> is the wheel rolled away from the user, and a positive <c>Delta.X</c> a tilt to the right.</summary>
public readonly struct MouseWheelEventData
{
    public Vector2F Delta { get; }
    /// <summary>Where the mouse was: device pixels from the window's client-area top-left, as a move reports it.</summary>
    public Vector2F Position { get; }
    public KeyModifiers Modifiers { get; }

    public MouseWheelEventData(Vector2F delta, Vector2F position, KeyModifiers modifiers)
    {
        Delta = delta;
        Position = position;
        Modifiers = modifiers;
    }
}
