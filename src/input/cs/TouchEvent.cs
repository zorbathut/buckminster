namespace Buckminster.Input;

/// <summary>A finger touching the window, moving on it or lifting. Each touch is a contact with a number of its own, never used again in the run, that goes down once and comes up once, in the window it went down in. No mouse event is ever made from a touch.</summary>
public readonly struct TouchEventData
{
    /// <summary>Which contact.</summary>
    public uint Contact { get; }
    public TouchPhase Phase { get; }
    /// <summary>True for an Up the user didn't make: the system took the touch for a gesture of its own, or the window lost focus. Input that acts on a lift, such as a button's tap, should treat it as a cancel.</summary>
    public bool Cancelled { get; }
    /// <summary>Where the contact is: device pixels from the window's client-area top-left, as the mouse's position is. A contact keeps its window wherever it goes, so it may lie outside. A cancelled one is where it was last.</summary>
    public Vector2F Position { get; }

    public TouchEventData(uint contact, TouchPhase phase, bool cancelled, Vector2F position)
    {
        Contact = contact;
        Phase = phase;
        Cancelled = cancelled;
        Position = position;
    }
}
