namespace Buckminster.Input;

/// <summary>A gamepad button going down or up. Every press gets exactly one release: the pad disconnecting, or the app losing focus, releases what's still held, marked <see cref="Cancelled"/>.</summary>
public readonly struct GamepadButtonEventData
{
    public GamepadButton Button { get; }
    public bool Pressed { get; }
    /// <summary>True for a release the user didn't make (a disconnect, a focus loss). Input that acts on a release should treat it as a cancel.</summary>
    public bool Cancelled { get; }

    public GamepadButtonEventData(GamepadButton button, bool pressed, bool cancelled)
    {
        Button = button;
        Pressed = pressed;
        Cancelled = cancelled;
    }
}

/// <summary>A gamepad axis moving: its latest value, at most once per engine pump. A stick's runs from -1 to 1, positive right and down; a trigger's from 0 to 1. The value is the platform's, with no deadzone applied.</summary>
public readonly struct GamepadAxisEventData
{
    public GamepadAxis Axis { get; }
    public float Value { get; }

    public GamepadAxisEventData(GamepadAxis axis, float value)
    {
        Axis = axis;
        Value = value;
    }
}
