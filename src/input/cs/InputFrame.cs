using System;
using System.Collections.Generic;
using System.Linq;

namespace Buckminster.Input;

/// <summary>The raw input one sim tick reads: the keys and mouse buttons held as the tick's pump ended, those pressed and released since the last tick, the pointer, the wheel and the view, all from the main window. Immutable, with value equality. A press and its release within one pump are both in one frame, so a tap is never lost; the order of events within a pump isn't kept. <see cref="InputSampler"/> builds them.</summary>
public sealed class InputFrame : IEquatable<InputFrame>
{
    private readonly KeyCode[] keysHeld;
    private readonly KeyCode[] keysPressed;
    private readonly KeyCode[] keysReleased;
    private readonly MouseButton[] buttonsHeld;
    private readonly MouseButton[] buttonsPressed;
    private readonly MouseButton[] buttonsReleased;

    // Each set sorted, so equal frames compare and hash alike.
    internal InputFrame(IEnumerable<KeyCode> keysHeld, IEnumerable<KeyCode> keysPressed, IEnumerable<KeyCode> keysReleased, IEnumerable<MouseButton> buttonsHeld, IEnumerable<MouseButton> buttonsPressed, IEnumerable<MouseButton> buttonsReleased, Vector2F? pointer, Vector2F wheel, Vector2I view)
    {
        this.keysHeld = keysHeld.Order().ToArray();
        this.keysPressed = keysPressed.Order().ToArray();
        this.keysReleased = keysReleased.Order().ToArray();
        this.buttonsHeld = buttonsHeld.Order().ToArray();
        this.buttonsPressed = buttonsPressed.Order().ToArray();
        this.buttonsReleased = buttonsReleased.Order().ToArray();
        Pointer = pointer;
        Wheel = wheel;
        View = view;
    }

    /// <summary>No input: nothing held or moved, no pointer, an empty view. What a run with no windows ticks with.</summary>
    public static InputFrame Empty { get; } = new InputFrame(Array.Empty<KeyCode>(), Array.Empty<KeyCode>(), Array.Empty<KeyCode>(), Array.Empty<MouseButton>(), Array.Empty<MouseButton>(), Array.Empty<MouseButton>(), null, Vector2F.Zero, new Vector2I(0, 0));

    /// <summary>Where the pointer is, in the main window's physical pixels from its client area's top-left (y down); null while it's outside the window, and before it has been seen. While a button is held the window keeps the pointer, so it may then lie outside the view.</summary>
    public Vector2F? Pointer { get; }

    /// <summary>The wheel's turn since the last tick, in notches: positive y rolls away from the user, positive x tilts right.</summary>
    public Vector2F Wheel { get; }

    /// <summary>The main window's client size in physical pixels.</summary>
    public Vector2I View { get; }

    /// <summary>Whether <paramref name="code"/> was down as the tick's pump ended.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="code"/> is <see cref="KeyCode.Unidentified"/>, which several keys share, or not a declared key.</exception>
    public bool IsKeyHeld(KeyCode code)
    {
        return Contains(keysHeld, Checked(code));
    }

    /// <summary>Whether <paramref name="code"/> went down since the last tick (repeats aren't presses).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="code"/> is <see cref="KeyCode.Unidentified"/> or not a declared key.</exception>
    public bool IsKeyPressed(KeyCode code)
    {
        return Contains(keysPressed, Checked(code));
    }

    /// <summary>Whether <paramref name="code"/> came up since the last tick, a release the user didn't make (a focus loss) included.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="code"/> is <see cref="KeyCode.Unidentified"/> or not a declared key.</exception>
    public bool IsKeyReleased(KeyCode code)
    {
        return Contains(keysReleased, Checked(code));
    }

    /// <summary>Whether <paramref name="button"/> was down as the tick's pump ended.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="button"/> is <see cref="MouseButton.Unidentified"/>, which several buttons share, or not a declared button.</exception>
    public bool IsMouseButtonHeld(MouseButton button)
    {
        return Contains(buttonsHeld, Checked(button));
    }

    /// <summary>Whether <paramref name="button"/> went down since the last tick.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="button"/> is <see cref="MouseButton.Unidentified"/> or not a declared button.</exception>
    public bool IsMouseButtonPressed(MouseButton button)
    {
        return Contains(buttonsPressed, Checked(button));
    }

    /// <summary>Whether <paramref name="button"/> came up since the last tick, a cancelled release included.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="button"/> is <see cref="MouseButton.Unidentified"/> or not a declared button.</exception>
    public bool IsMouseButtonReleased(MouseButton button)
    {
        return Contains(buttonsReleased, Checked(button));
    }

    public bool Equals(InputFrame? other)
    {
        return other != null
            && keysHeld.SequenceEqual(other.keysHeld)
            && keysPressed.SequenceEqual(other.keysPressed)
            && keysReleased.SequenceEqual(other.keysReleased)
            && buttonsHeld.SequenceEqual(other.buttonsHeld)
            && buttonsPressed.SequenceEqual(other.buttonsPressed)
            && buttonsReleased.SequenceEqual(other.buttonsReleased)
            && Pointer == other.Pointer
            && Wheel == other.Wheel
            && View == other.View;
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as InputFrame);
    }

    public override int GetHashCode()
    {
        HashCode hash = new HashCode();
        foreach (KeyCode code in keysHeld.Concat(keysPressed).Concat(keysReleased))
        {
            hash.Add(code);
        }
        foreach (MouseButton button in buttonsHeld.Concat(buttonsPressed).Concat(buttonsReleased))
        {
            hash.Add(button);
        }
        hash.Add(Pointer);
        hash.Add(Wheel);
        hash.Add(View);
        return hash.ToHashCode();
    }

    private static bool Contains<T>(T[] sorted, T value)
    {
        return Array.BinarySearch(sorted, value) >= 0;
    }

    private static KeyCode Checked(KeyCode code)
    {
        if (code == KeyCode.Unidentified || !Enum.IsDefined(code))
        {
            throw new ArgumentOutOfRangeException(nameof(code), code, code == KeyCode.Unidentified ? "Unidentified stands for several keys, so it can't be asked about." : "Not a declared key.");
        }
        return code;
    }

    private static MouseButton Checked(MouseButton button)
    {
        if (button == MouseButton.Unidentified || !Enum.IsDefined(button))
        {
            throw new ArgumentOutOfRangeException(nameof(button), button, button == MouseButton.Unidentified ? "Unidentified stands for several buttons, so it can't be asked about." : "Not a declared button.");
        }
        return button;
    }
}
