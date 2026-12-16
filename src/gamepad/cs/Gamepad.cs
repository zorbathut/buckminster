using System;
using System.Collections.Generic;

namespace Buckminster.Input;

/// <summary>One connection of a gamepad, from its connect to its disconnect. A pad that comes back is a new <see cref="Gamepad"/>: recognizing it (by <see cref="VendorId"/>, <see cref="ProductId"/>, <see cref="Name"/>) is the game's call, since platforms disagree on what "the same pad" is. Its held buttons and axis values are updated before its events fire, and read released and centred once it has disconnected, since a pad can be unplugged at any moment.</summary>
public sealed class Gamepad
{
    private readonly HashSet<GamepadButton> held = new HashSet<GamepadButton>();
    private readonly float[] axes = new float[Enum.GetValues<GamepadAxis>().Length];

    internal Gamepad(int id, string name, ushort? vendorId, ushort? productId, bool isMapped)
    {
        Id = id;
        Name = name;
        VendorId = vendorId;
        ProductId = productId;
        IsMapped = isMapped;
        IsConnected = true;
    }

    /// <summary>A button went down or up. Every press gets exactly one release.</summary>
    public event Action<Gamepad, GamepadButtonEventData>? Button;

    /// <summary>An axis moved, at most once per engine pump.</summary>
    public event Action<Gamepad, GamepadAxisEventData>? AxisMoved;

    /// <summary>The pad disconnected, after the releases of what it held and the centring of its axes.</summary>
    public event Action<Gamepad>? Disconnected;

    /// <summary>Numbers this run's connections in the order they connected, from 0, the same on every run given the same input.</summary>
    public int Id { get; }

    /// <summary>The platform's name for the pad. Platforms name the same pad differently.</summary>
    public string Name { get; }

    /// <summary>The pad's USB vendor id, or null when the platform doesn't say.</summary>
    public ushort? VendorId { get; }

    /// <summary>The pad's USB product id, or null when the platform doesn't say.</summary>
    public ushort? ProductId { get; }

    /// <summary>Whether the platform maps the pad onto the standard layout. An unmapped pad reports no buttons or axes.</summary>
    public bool IsMapped { get; }

    public bool IsConnected { get; private set; }

    /// <summary>Whether <paramref name="button"/> is down, as of the last record the pad dispatched (true inside its press's <see cref="Button"/> handler); false once the pad has disconnected.</summary>
    /// <exception cref="InvalidOperationException">Asked from sim code (<see cref="SimLockout"/>).</exception>
    public bool IsButtonHeld(GamepadButton button)
    {
        SimLockout.Refuse("Gamepad.IsButtonHeld", "pads aren't in the sim's input frame yet (CLAUDE-scene.md \"Not yet\"), so a sim can't read them deterministically");
        if (!Enum.IsDefined(button))
        {
            throw new ArgumentOutOfRangeException(nameof(button), button, "not a declared GamepadButton");
        }
        return held.Contains(button);
    }

    /// <summary>Where <paramref name="axis"/> is, as of the last record the pad dispatched: a stick's from -1 to 1, positive right and down, a trigger's from 0 to 1, the platform's value with no deadzone; 0 once the pad has disconnected.</summary>
    /// <exception cref="InvalidOperationException">Asked from sim code (<see cref="SimLockout"/>).</exception>
    public float AxisValue(GamepadAxis axis)
    {
        SimLockout.Refuse("Gamepad.AxisValue", "pads aren't in the sim's input frame yet (CLAUDE-scene.md \"Not yet\"), so a sim can't read them deterministically");
        if (!Enum.IsDefined(axis))
        {
            throw new ArgumentOutOfRangeException(nameof(axis), axis, "not a declared GamepadAxis");
        }
        return axes[(int)axis];
    }

    internal void Dispatch(GamepadButtonEventData button)
    {
        if (button.Pressed)
        {
            held.Add(button.Button);
        }
        else
        {
            held.Remove(button.Button);
        }
        Button?.Invoke(this, button);
    }

    internal void Dispatch(GamepadAxisEventData axis)
    {
        axes[(int)axis.Axis] = axis.Value;
        AxisMoved?.Invoke(this, axis);
    }

    internal void Disconnect()
    {
        Forget();
        Disconnected?.Invoke(this);
    }

    // Ends the connection with no event: the module is shutting down.
    internal void Forget()
    {
        IsConnected = false;
        held.Clear();
        Array.Clear(axes);
    }
}
