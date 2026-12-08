using System;

namespace Buckminster.Input;

/// <summary>What the platform's text input (the IME, and on the web the page's text element) is told about the field being edited: what a UI's editing shows (<c>UiInput.TextInputOf</c>) and what a window's text agent is fed (<c>Window.SetTextInput</c>). <paramref name="Session"/> is never 0, and changes whenever editing moves to another field or the app replaces the text: a change resets the IME, so a composition in flight never lands elsewhere. <paramref name="Value"/> and the selection (indices into it) are the field's committed text, which the web mirrors. <paramref name="Caret"/>, in the surface's (the window's) pixels, is where the IME puts its candidate window.</summary>
public readonly record struct TextInputState(ulong Session, string Value, int SelectionStart, int SelectionEnd, Rect2F Caret)
{
    /// <summary>Throws on a state that can't be: a session of 0, or a selection outside the value.</summary>
    public void Validate()
    {
        if (Session == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Session), "a text-input session is never 0, which means nothing is editing");
        }
        ArgumentNullException.ThrowIfNull(Value, nameof(Value));
        if (SelectionStart < 0 || SelectionEnd < 0 || SelectionStart > Value.Length || SelectionEnd > Value.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(SelectionStart), $"the selection {SelectionStart}..{SelectionEnd} isn't within the {Value.Length}-character value");
        }
    }
}
