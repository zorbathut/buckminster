using System;
using System.Collections.Generic;

namespace Buckminster.Input;

/// <summary>Turns one window's input events into an <see cref="InputFrame"/> per sim tick. Fed the window's events as they're dispatched, then <see cref="EndPump"/> once the pump's events are all in; each tick then takes <see cref="NextTick"/>. Held state, the pointer, the touches, the view and the safe area are as of the last pump. A press, release or wheel turn lands in the first tick after the pump it came in, or after a later pump when a pump had no tick, so none is lost or seen twice.</summary>
public sealed class InputSampler
{
    private readonly Edges arriving = new Edges();
    private readonly Edges untaken = new Edges();
    private readonly SortedSet<KeyCode> keysHeld = new SortedSet<KeyCode>();
    private readonly SortedSet<MouseButton> buttonsHeld = new SortedSet<MouseButton>();
    // Where each contact still down is, by number, so in the order they went down.
    private readonly SortedDictionary<uint, Vector2F> touches = new SortedDictionary<uint, Vector2F>();
    private Vector2F? pointer;
    private Vector2I view = new Vector2I(0, 0);
    private Insets safeArea;
    // The held state, touches, pointer, view and safe area as the last pump ended.
    private KeyCode[] pumpKeysHeld = Array.Empty<KeyCode>();
    private MouseButton[] pumpButtonsHeld = Array.Empty<MouseButton>();
    private KeyValuePair<uint, Vector2F>[] pumpTouches = Array.Empty<KeyValuePair<uint, Vector2F>>();
    private Vector2F? pumpPointer;
    private Vector2I pumpView = new Vector2I(0, 0);
    private Insets pumpSafeArea;

    /// <summary>A key event of the window. Repeats change nothing; a key the platform can't identify is left out, since a frame can't be asked about it.</summary>
    public void AddKey(KeyEventData key)
    {
        if (key.Code == KeyCode.Unidentified || key.Repeat)
        {
            return;
        }
        if (key.Pressed)
        {
            keysHeld.Add(key.Code);
            arriving.KeysPressed.Add(key.Code);
        }
        else
        {
            keysHeld.Remove(key.Code);
            arriving.KeysReleased.Add(key.Code);
        }
    }

    /// <summary>A mouse button event of the window; one the platform can't identify is left out.</summary>
    public void AddMouseButton(MouseButtonEventData button)
    {
        pointer = button.Position;
        if (button.Button == MouseButton.Unidentified)
        {
            return;
        }
        if (button.Pressed)
        {
            buttonsHeld.Add(button.Button);
            arriving.ButtonsPressed.Add(button.Button);
        }
        else
        {
            buttonsHeld.Remove(button.Button);
            arriving.ButtonsReleased.Add(button.Button);
        }
    }

    /// <summary>A pointer move in the window.</summary>
    public void AddMouseMove(MouseMoveEventData move)
    {
        pointer = move.Position;
    }

    /// <summary>A wheel turn in the window.</summary>
    public void AddMouseWheel(MouseWheelEventData turn)
    {
        pointer = turn.Position;
        arriving.Wheel += turn.Delta;
    }

    /// <summary>The pointer entering or leaving the window; outside, the frame has no pointer.</summary>
    public void SetMouseInside(bool inside)
    {
        if (!inside)
        {
            pointer = null;
        }
    }

    /// <summary>A touch in the window.</summary>
    public void AddTouch(TouchEventData touch)
    {
        switch (touch.Phase)
        {
            case TouchPhase.Down:
                touches[touch.Contact] = touch.Position;
                arriving.TouchesPressed.Add(touch.Contact);
                break;
            case TouchPhase.Move:
                touches[touch.Contact] = touch.Position;
                break;
            case TouchPhase.Up:
                touches.Remove(touch.Contact);
                arriving.TouchesReleased[touch.Contact] = (touch.Position, touch.Cancelled);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(touch), touch.Phase, "Not a declared touch phase.");
        }
    }

    /// <summary>The window's client size in physical pixels.</summary>
    public void SetView(uint width, uint height)
    {
        view = new Vector2I((int)width, (int)height);
    }

    /// <summary>The window's safe area.</summary>
    public void SetSafeArea(Insets insets)
    {
        safeArea = insets;
    }

    /// <summary>Ends a pump: the ticks after it read what has arrived so far.</summary>
    public void EndPump()
    {
        untaken.Take(arriving);
        pumpKeysHeld = new KeyCode[keysHeld.Count];
        keysHeld.CopyTo(pumpKeysHeld);
        pumpButtonsHeld = new MouseButton[buttonsHeld.Count];
        buttonsHeld.CopyTo(pumpButtonsHeld);
        pumpTouches = new KeyValuePair<uint, Vector2F>[touches.Count];
        touches.CopyTo(pumpTouches, 0);
        pumpPointer = pointer;
        pumpView = view;
        pumpSafeArea = safeArea;
    }

    /// <summary>Forgets the presses, releases and wheel turns no tick has taken, for input that came when nothing ticked and is too old to act on. What is held stays held.</summary>
    public void DropEdges()
    {
        arriving.Clear();
        untaken.Clear();
    }

    /// <summary>The frame for the next tick: the last pump's state, with every edge no tick has taken yet.</summary>
    public InputFrame NextTick()
    {
        List<TouchContact> contacts = new List<TouchContact>();
        foreach ((uint id, Vector2F position) in pumpTouches)
        {
            contacts.Add(new TouchContact(id, position, untaken.TouchesPressed.Contains(id), false, false));
        }
        foreach ((uint id, (Vector2F position, bool cancelled)) in untaken.TouchesReleased)
        {
            contacts.Add(new TouchContact(id, position, untaken.TouchesPressed.Contains(id), true, cancelled));
        }
        InputFrame frame = new InputFrame(pumpKeysHeld, untaken.KeysPressed, untaken.KeysReleased, pumpButtonsHeld, untaken.ButtonsPressed, untaken.ButtonsReleased, pumpPointer, untaken.Wheel, contacts, pumpView, pumpSafeArea);
        untaken.Clear();
        return frame;
    }

    // Presses, releases, touches begun and ended, and the wheel's turn over some span of events.
    private sealed class Edges
    {
        public SortedSet<KeyCode> KeysPressed { get; } = new SortedSet<KeyCode>();
        public SortedSet<KeyCode> KeysReleased { get; } = new SortedSet<KeyCode>();
        public SortedSet<MouseButton> ButtonsPressed { get; } = new SortedSet<MouseButton>();
        public SortedSet<MouseButton> ButtonsReleased { get; } = new SortedSet<MouseButton>();
        public HashSet<uint> TouchesPressed { get; } = new HashSet<uint>();
        public Dictionary<uint, (Vector2F Position, bool Cancelled)> TouchesReleased { get; } = new Dictionary<uint, (Vector2F, bool)>();
        public Vector2F Wheel { get; set; }

        // Moves other's edges into these, leaving other empty.
        public void Take(Edges other)
        {
            KeysPressed.UnionWith(other.KeysPressed);
            KeysReleased.UnionWith(other.KeysReleased);
            ButtonsPressed.UnionWith(other.ButtonsPressed);
            ButtonsReleased.UnionWith(other.ButtonsReleased);
            TouchesPressed.UnionWith(other.TouchesPressed);
            foreach ((uint id, (Vector2F, bool) end) in other.TouchesReleased)
            {
                TouchesReleased[id] = end;
            }
            Wheel += other.Wheel;
            other.Clear();
        }

        public void Clear()
        {
            KeysPressed.Clear();
            KeysReleased.Clear();
            ButtonsPressed.Clear();
            ButtonsReleased.Clear();
            TouchesPressed.Clear();
            TouchesReleased.Clear();
            Wheel = Vector2F.Zero;
        }
    }
}
