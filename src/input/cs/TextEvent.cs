namespace Buckminster.Input;

/// <summary>Text to insert at the caret of whatever is editing: typed, committed by the IME, or pasted. It holds no control characters, except a paste's line breaks (as <c>\n</c>) and tabs.</summary>
public readonly struct TextInsertEventData
{
    public string Text { get; }
    public TextInsertKind Kind { get; }
    /// <summary>The text-input session (<c>TextInputState.Session</c>) current when the platform queued it. A <see cref="TextInsertKind.Composed"/> insert from a session that has since changed ends a composition already committed or dropped, and is to be dropped.</summary>
    public ulong Session { get; }

    public TextInsertEventData(string text, TextInsertKind kind, ulong session)
    {
        Text = text;
        Kind = kind;
        Session = session;
    }
}

/// <summary>The IME's composition changed: <see cref="Text"/> replaces the whole composition, and empty clears it. A composed insert ends the composition, with a clear before it when one showed.</summary>
public readonly struct TextPreeditEventData
{
    public string Text { get; }
    /// <summary>Whether the IME shows a caret in the composition, from <see cref="CursorStart"/> to <see cref="CursorEnd"/> (indices into <see cref="Text"/>; equal for a caret, apart for a highlighted clause).</summary>
    public bool HasCursor { get; }
    public int CursorStart { get; }
    public int CursorEnd { get; }
    /// <summary>As <see cref="TextInsertEventData.Session"/>: composition from a session that has since changed is to be dropped.</summary>
    public ulong Session { get; }

    public TextPreeditEventData(string text, bool hasCursor, int cursorStart, int cursorEnd, ulong session)
    {
        Text = text;
        HasCursor = hasCursor;
        CursorStart = cursorStart;
        CursorEnd = cursorEnd;
        Session = session;
    }
}

/// <summary>Delete one character from the caret of whatever is editing, from a keyboard that deletes without sending a key (Android's).</summary>
public readonly struct TextDeleteEventData
{
    public TextDeleteDirection Direction { get; }

    public TextDeleteEventData(TextDeleteDirection direction)
    {
        Direction = direction;
    }
}
