namespace Buckminster.Input;

public readonly struct KeyEventData
{
    public KeyCode Code { get; }
    public bool Pressed { get; }
    // True for OS auto-repeat while the key is held.
    public bool Repeat { get; }
    /// <summary>The modifier keys held once this event has applied: a Shift press carries <c>Shift</c>, and its release drops it unless the other Shift is still down.</summary>
    public KeyModifiers Modifiers { get; }

    public KeyEventData(KeyCode code, bool pressed, bool repeat, KeyModifiers modifiers)
    {
        Code = code;
        Pressed = pressed;
        Repeat = repeat;
        Modifiers = modifiers;
    }
}
