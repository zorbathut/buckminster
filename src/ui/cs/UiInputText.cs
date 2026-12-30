using System;
using System.Collections.Generic;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>What a behaviour editing text shows the platform: its committed text, its selection, and its caret, in its node's logical coordinates from the node's top-left.</summary>
public readonly record struct TextEditView(string Value, int SelectionStart, int SelectionEnd, Rect2F Caret);

/// <summary>The platform's clipboard, as the UI uses it. A host bridge (<c>UiWindowInput</c>) sets <see cref="UiInput.Clipboard"/> to one.</summary>
public interface IUiClipboard
{
    /// <summary>Puts <paramref name="text"/> on the clipboard.</summary>
    void Write(string text);

    /// <summary>Asks for the clipboard's text, which comes back as a paste (<see cref="TextInsertKind.Pasted"/>) to whatever is editing. On the web the browser's own paste chord delivers it instead, and this does nothing.</summary>
    void RequestPaste();
}

// Text: typed text, the IME's composition and deletions, which go to the node a user is editing. Editing is a session on one node, distinct from focus: it needs focus, but a focused node needn't be editing.
public sealed partial class UiInput
{
    private ulong nextEditSession = 1;

    /// <summary>The platform clipboard, which text fields copy to and paste from; null (the default) for none, when copying does nothing.</summary>
    public IUiClipboard? Clipboard { get; set; }

    /// <summary>Raised at the end of every <see cref="Update"/>, once hover and the invariants have caught up: where a bridge reads what changed during the frame, such as <see cref="TextInputOf"/>.</summary>
    public event Action<UiInput>? Updated;

    /// <summary>Text for <paramref name="user"/>: typed, committed by the IME, or pasted. It goes to the node the user is editing, at its caret; with nothing being edited it is <see cref="InputResult.Unused"/>, the game's. A composed insert from a session that has since ended is dropped.</summary>
    public InputResult TextInsert(UiUser user, TextInsertEventData text)
    {
        CheckUser(user);
        return Run(() => DeliverText(user, new TextEntry(user, text, default, default, TextEntryKind.Insert), text.Kind == TextInsertKind.Composed ? text.Session : null));
    }

    /// <summary>The IME's composition for <paramref name="user"/>, replacing the last; empty clears it. It goes to the node the user is editing, and is dropped once that session has ended.</summary>
    public InputResult TextPreedit(UiUser user, TextPreeditEventData preedit)
    {
        CheckUser(user);
        return Run(() => DeliverText(user, new TextEntry(user, default, preedit, default, TextEntryKind.Preedit), preedit.Session));
    }

    /// <summary>A deletion for <paramref name="user"/> from a keyboard that sends no key for it, for the node the user is editing.</summary>
    public InputResult TextDelete(UiUser user, TextDeleteEventData delete)
    {
        CheckUser(user);
        return Run(() => DeliverText(user, new TextEntry(user, default, default, delete, TextEntryKind.Delete), null));
    }

    /// <summary>What <paramref name="user"/>'s editing shows the platform, or null when the user is editing nothing.</summary>
    public TextInputState? TextInputOf(UiUser user)
    {
        CheckUser(user);
        if (user.Editing is not UiNode node || !node.IsPlaced)
        {
            return null;
        }
        foreach (InputBehavior behavior in BehaviorsOf(node))
        {
            if (behavior.EditView(user) is TextEditView view)
            {
                Rect2F edges = node.PhysicalEdges();
                float scale = node.EffectiveScale;
                Rect2F caret = new Rect2F(edges.Min + view.Caret.Min * scale, edges.Min + view.Caret.Max * scale);
                return new TextInputState(user.EditSession, view.Value, view.SelectionStart, view.SelectionEnd, caret);
            }
        }
        return null;
    }

    private InputResult DeliverText(UiUser user, TextEntry input, ulong? session)
    {
        // Composition is only ever the UI's: the IME is off while nothing is editing, so composition arriving then, or stamped with a session that has ended (editing moved, the app replaced the text), was in flight when it did. Expected; dropped, never handed to the game.
        if (session is ulong stamped && (user.Editing == null || stamped != user.EditSession))
        {
            return InputResult.Used;
        }
        if (user.Editing is not UiNode node)
        {
            return AnyModal() ? InputResult.Blocked : InputResult.Unused;
        }
        input.Node = node;
        foreach (InputBehavior behavior in BehaviorsOf(node))
        {
            if (!Reachable(node))
            {
                break;
            }
            Call(node, "text", () => behavior.Text(input));
        }
        ShowFocus(user, true);
        return InputResult.Used;
    }

    // Checked at the start of editing: the user can type, and the node can take focus and isn't someone else's. Refused with an exception, for code that asked for the impossible.
    internal void BeginEditing(UiUser user, UiNode node)
    {
        if (!TryBeginEditing(user, node, out string? why))
        {
            throw new InvalidOperationException(why);
        }
    }

    // A field starting its own editing (a press, Accept, Tab, typing): false, quietly, when it can't now, as a press can't focus a node beneath a menu holding focus. Expected; the field just doesn't edit.
    internal bool TryBeginEditing(UiUser user, UiNode node, out string? why)
    {
        CheckUser(user);
        if (!user.TypesText)
        {
            throw new InvalidOperationException($"UI input: user {user.Index} has no text source to edit node {node.Id} with.");
        }
        if (node.Focusable == Focusable.None || node.Root?.Input != this)
        {
            throw new ArgumentException($"UI input: node {node.Id} can't be edited: it {(node.Focusable == Focusable.None ? "isn't focusable" : "is in a root this input doesn't serve")}.", nameof(node));
        }
        if (busy)
        {
            why = StartEditing(user, node);
            return why == null;
        }
        string? refused = null;
        Run(() =>
        {
            refused = StartEditing(user, node);
            return 0;
        });
        why = refused;
        return why == null;
    }

    private string? StartEditing(UiUser user, UiNode node)
    {
        if (user.Editing == node)
        {
            return null;
        }
        foreach (UiUser other in users)
        {
            if (other != user && other.Editing == node)
            {
                return $"UI input: node {node.Id} is being edited by user {other.Index}.";
            }
        }
        if (!CanFocus(node))
        {
            return $"UI input: node {node.Id} can't be edited now: it isn't in an attached tree, enabled and clear of any modal.";
        }
        UiNode? top = TopNavigationScope(AllTops());
        if (top != null && Below(node, top))
        {
            return $"UI input: node {node.Id} can't be edited now: it is under navigation scope node {top.Id}, which holds focus.";
        }
        EndEditing(user, commit: true);
        if (user.Focused != node)
        {
            Focus(user, node, reveal: true, keepCross: false, FocusCause.Code);
        }
        user.Editing = node;
        user.EditSession = nextEditSession++;
        EditingChange started = new EditingChange(user, node, true, true);
        foreach (InputBehavior behavior in BehaviorsOf(node))
        {
            Queue(node, "editing change", () => behavior.EditingChanged(started));
        }
        return null;
    }

    internal void RequestEndEditing(UiUser user, bool commit)
    {
        CheckUser(user);
        if (busy)
        {
            EndEditing(user, commit);
            return;
        }
        Run(() =>
        {
            EndEditing(user, commit);
            return 0;
        });
    }

    // Ends the user's editing, committing or cancelling it; its behaviours hear it once the step is done.
    private void EndEditing(UiUser user, bool commit)
    {
        if (user.Editing is not UiNode node)
        {
            return;
        }
        user.Editing = null;
        EditingChange ended = new EditingChange(user, node, false, commit);
        foreach (InputBehavior behavior in BehaviorsOf(node))
        {
            Queue(node, "editing change", () => behavior.EditingChanged(ended));
        }
    }

    internal void RenewEditSession(UiUser user)
    {
        if (user.Editing != null)
        {
            user.EditSession = nextEditSession++;
        }
    }

    // The invariant, at every step after focus settles: a user edits only the node they focus, and only while it can hold focus. Anything else ends the session, committing it: the user's work is kept whatever took it away.
    private void EnsureEditing()
    {
        foreach (UiUser user in users)
        {
            if (user.Editing is UiNode node && (user.Focused != node || !CanFocus(node)))
            {
                EndEditing(user, commit: true);
            }
        }
    }

    private void RaiseUpdated()
    {
        Updated?.Invoke(this);
    }
}

/// <summary>Which kind of text input a <see cref="TextEntry"/> is.</summary>
public enum TextEntryKind
{
    /// <summary><see cref="TextEntry.Insert"/>: text to insert at the caret.</summary>
    Insert,
    /// <summary><see cref="TextEntry.Preedit"/>: the IME's composition.</summary>
    Preedit,
    /// <summary><see cref="TextEntry.Delete"/>: a deletion from a keyboard that sends no key.</summary>
    Delete,
}

/// <summary>Text for the node a user is editing: one of an insert, the IME's composition, or a deletion, as <see cref="Kind"/> says.</summary>
public sealed class TextEntry
{
    internal TextEntry(UiUser user, TextInsertEventData insert, TextPreeditEventData preedit, TextDeleteEventData delete, TextEntryKind kind)
    {
        User = user;
        Insert = insert;
        Preedit = preedit;
        Delete = delete;
        Kind = kind;
        Node = null!;
    }

    public UiUser User { get; }

    public TextEntryKind Kind { get; }

    public TextInsertEventData Insert { get; }

    public TextPreeditEventData Preedit { get; }

    public TextDeleteEventData Delete { get; }

    /// <summary>The node being edited.</summary>
    public UiNode Node { get; internal set; }
}

/// <summary>A user starting or ending editing on a node.</summary>
public sealed class EditingChange
{
    internal EditingChange(UiUser user, UiNode node, bool started, bool commit)
    {
        User = user;
        Node = node;
        Started = started;
        Commit = commit;
    }

    public UiUser User { get; }

    public UiNode Node { get; }

    public bool Started { get; }

    /// <summary>For an end: whether the user's work is kept (Enter, focus moving on, the node leaving) or withdrawn (Escape, a cancel from code).</summary>
    public bool Commit { get; }
}
