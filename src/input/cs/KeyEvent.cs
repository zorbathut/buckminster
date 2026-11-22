namespace Buckminster;

public readonly struct KeyEventData
{
    public KeyCode Code { get; }
    public bool Pressed { get; }
    // True for OS auto-repeat while the key is held.
    public bool Repeat { get; }
    public KeyModifiers Modifiers { get; }

    public KeyEventData(KeyCode code, bool pressed, bool repeat, KeyModifiers modifiers)
    {
        Code = code;
        Pressed = pressed;
        Repeat = repeat;
        Modifiers = modifiers;
    }
}
