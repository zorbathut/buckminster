using System;

namespace Buckminster;

// Mirrors the Rust MODIFIER_* bits (declared beside EventKey).
[Flags]
public enum KeyModifiers : uint
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
    Meta = 8,
}

public readonly struct KeyEventData
{
    public KeyCode Code { get; }
    public bool Pressed { get; }
    // True for OS auto-repeat while the key is held -- a flag on the same event, not a separate kind.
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
