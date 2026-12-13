using System.Text;

namespace Buckminster.Input;

/// <summary>A physical key going down, repeating or coming up. Every press gets exactly one release, in the window it went down in: a window losing focus releases what's still held, marked <see cref="Cancelled"/>, in press order and with no modifiers, before its focus change; a release the platform lost goes out, cancelled, before the key's next press; when a key event without Meta follows one with it (Meta's own release, usually), every non-modifier key still held goes out cancelled ahead of it, since macOS browsers lose the release of a key let go while Command is down; on every platform alike, a key still held across a Command tap comes up then, and its later repeats and release are dropped; a key already down when focus came is never reported, nor are its repeats and release.</summary>
public readonly struct KeyEventData
{
    public KeyCode Code { get; }
    /// <summary>The character the key types under the active layout with no modifiers held, or U+0000 for a key that types none (Enter, an arrow, a modifier). Match shortcuts through <see cref="ShortcutCode"/>; game bindings stay on <see cref="Code"/>. On the web only Shift is undone, so a shifted symbol reads as itself and a character AltGr or Option made reads as U+0000.</summary>
    public Rune Character { get; }
    public bool Pressed { get; }
    // True for OS auto-repeat while the key is held.
    public bool Repeat { get; }
    /// <summary>True for a release made for the platform, which didn't report one as it happened: the window lost focus with the key down, or the key's release may have been lost (see the event's summary). A release the platform reports later pairs with nothing. Input that acts on a release should treat it as a cancel.</summary>
    public bool Cancelled { get; }
    /// <summary>The modifier keys held once this event has applied: a Shift press carries <c>Shift</c>, and its release drops it unless the other Shift is still down.</summary>
    public KeyModifiers Modifiers { get; }

    public KeyEventData(KeyCode code, Rune character, bool pressed, bool repeat, bool cancelled, KeyModifiers modifiers)
    {
        Code = code;
        Character = character;
        Pressed = pressed;
        Repeat = repeat;
        Cancelled = cancelled;
        Modifiers = modifiers;
    }

    /// <summary>Whether the modifiers make this key a command (Ctrl+Z, Cmd+C) rather than typing: Control without Alt (Control with Alt is Windows' AltGr, which types) or Meta. The same rule decides which keys' text the platform drops (<c>buckminster_input::modifiers::is_command</c>).</summary>
    public bool IsCommand
    {
        get
        {
            return (Modifiers & KeyModifiers.Meta) != 0 || ((Modifiers & KeyModifiers.Control) != 0 && (Modifiers & KeyModifiers.Alt) == 0);
        }
    }

    /// <summary>The key a shortcut such as Ctrl+Z matches: for a key typing an ASCII letter or digit, the key that types it on a US layout, so Ctrl+Z follows the Z on AZERTY; for any other key, Russian's Я included, its physical <see cref="Code"/>, so shortcuts still work on layouts without Latin letters.</summary>
    public KeyCode ShortcutCode
    {
        get
        {
            int value = Character.Value;
            if (value >= 'a' && value <= 'z')
            {
                return (KeyCode)((uint)KeyCode.KeyA + (uint)(value - 'a'));
            }
            if (value >= 'A' && value <= 'Z')
            {
                return (KeyCode)((uint)KeyCode.KeyA + (uint)(value - 'A'));
            }
            if (value >= '0' && value <= '9')
            {
                return (KeyCode)((uint)KeyCode.Digit0 + (uint)(value - '0'));
            }
            return Code;
        }
    }
}
