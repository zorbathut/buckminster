using System;
using System.Collections.Generic;
using System.Globalization;
using Buckminster.Input;
using Buckminster.Text;

namespace Buckminster.Ui;

/// <summary>Where the caret goes when the app replaces a field's text while it is being edited (<see cref="LayoutTextField.SetText"/>).</summary>
public enum TextCaretPolicy
{
    /// <summary>To the end of the new text: chat cleared after sending, a recalled history line.</summary>
    End,
    /// <summary>Where it was, clamped to the new text.</summary>
    KeepClamped,
    /// <summary>The whole new text selected.</summary>
    SelectAll,
}

/// <summary>A change to a field's text: <see cref="Before"/> became <see cref="After"/> by replacing <see cref="RemovedLength"/> characters at <see cref="Start"/> with <see cref="InsertedLength"/> new ones. Indices count UTF-16 code units, as strings do.</summary>
public sealed record class TextEdit(string Before, string After, int Start, int RemovedLength, int InsertedLength);

/// <summary>An editable text field: a line, or with <see cref="Multiline"/> a paragraph, that a user types into, with a caret, selection, clipboard, undo, IME composition and a filter.</summary>
/// <remarks><para>Focusing it doesn't start editing: a press, Accept, Tab or assistive tech (focus arriving by <see cref="FocusCause.Sequential"/> or <see cref="FocusCause.Assistive"/>) or typing a character into it while it is focused does, and Enter (on a single line), Escape or focus leaving ends it. While a user edits it the field owns what it shows, so an app writing <see cref="Text"/> meanwhile (a sim echoing a tick late) never moves the caret or loses a keystroke; the value takes the user's text when the session commits, as a user change (<see cref="UserValue{T}.UserChanged"/>), and only if the user changed it. <see cref="SetText"/> is the app's way to change the text mid-session.</para>
/// <para>Composition (the IME's preedit) shows at the caret but is never part of the text: the filter, <see cref="MaxLength"/> and undo see it only once committed, and focus leaving commits it.</para>
/// <para>An editing field takes every key but Tab, so a game binding never fires while the user types; its key bindings (arrows, Home, End, Backspace, Delete, and with Control or Command: A, C, X, V, Z, Y) match by <see cref="KeyEventData.ShortcutCode"/>.</para></remarks>
public sealed class LayoutTextField : Layout
{
    private StyleText? style;
    private FontFamily[]? families;
    private float? size;
    private float? weight;
    private bool multiline;
    private int? maxLength;
    private Color? color;
    private Color selectionColor = Buckminster.Color.Linear(0.03f, 0.13f, 1f, 0.35f);
    private Color? caretColor;
    private readonly FieldBehavior behavior;

    // The session: who edits, the text as they've made it so far, the selection (anchor and focus, UTF-16 indices into the buffer) and the IME's composition, shown at the selection.
    private UiUser? editor;
    private string buffer = "";
    private string startValue = "";
    private int anchor;
    private int focus;
    private TextAffinity affinity;
    private string preedit = "";
    private int preeditCursor;
    private float? preferredX;
    private readonly List<(string Text, int Anchor, int Focus)> undo = new List<(string, int, int)>();
    private int undoAt;
    private EditGroup lastGroup;
    private int groupCaret;
    // How far a single line's text is scrolled to keep the caret in view, and the content width the last arrange gave it.
    private float scrollX;
    private float viewWidth;
    private GlyphCache? glyphs;

    private sealed record class GlyphCache(string Display, float Width, bool Rtl, TextSetting Setting, TextGlyph[] Glyphs);

    private enum EditGroup
    {
        None,
        Typing,
        DeletingBack,
        DeletingForward,
    }

    /// <summary>A field holding <paramref name="text"/>, in the text style its node inherits unless it sets its own.</summary>
    public LayoutTextField(string text)
    {
        behavior = new FieldBehavior(this);
        Text = new UserValue<string>(text, () => Owner?.Root.Input?.Time, value =>
        {
            ArgumentNullException.ThrowIfNull(value);
            return value;
        }, apply => Change(nameof(Text), Invalidation.Measure, () =>
        {
            apply();
            glyphs = null;
        }));
    }

    /// <summary>The field's committed text: what the app reads and writes. The user changes it when an editing session commits.</summary>
    public UserValue<string> Text { get; }

    /// <summary>Each user edit while a session is under way, once the filter has accepted it: for search-as-you-type, or showing that someone is typing. Read-only; to change the text mid-session, use <see cref="SetText"/>.</summary>
    public Action<TextEdit>? Edited { get; set; }

    /// <summary>Checks each user edit before it applies: given the edit, returns the text to accept (the proposed text, or a corrected one) or null to refuse it. Runs on typing, deleting, cutting, pasting and the IME's commit, never on composition in progress, and never on <see cref="SetText"/>.</summary>
    public Func<TextEdit, string?>? Filter { get; set; }

    /// <summary>The most text a user can enter, in user-perceived characters (grapheme clusters, so an emoji counts one); null for no limit, the default. An insert past it is cut short at a character boundary; text the app sets is never cut.</summary>
    public int? MaxLength
    {
        get
        {
            return maxLength;
        }
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxLength), value, "A maximum length must be non-negative.");
            }
            maxLength = value;
        }
    }

    /// <summary>Whether the field holds a paragraph: Enter inserts a line break, and lines wrap at the field's width. A multi-line field reveals its caret through an enclosing <see cref="LayoutScroll"/>; a single line scrolls itself.</summary>
    public bool Multiline
    {
        get
        {
            return multiline;
        }
        set
        {
            Set(ref multiline, value, Invalidation.Measure, nameof(Multiline));
        }
    }

    /// <summary>The field's own text style, or null (the default) for the one its node inherits (<see cref="Node.InheritedTextStyle"/>). The properties below override single fields of whichever applies.</summary>
    public StyleText? Style
    {
        get
        {
            return style;
        }
        set
        {
            if (Equals(style, value))
            {
                return;
            }
            value?.Validate("a text field's Style", Owner?.Root);
            Change(nameof(Style), Invalidation.Measure, () =>
            {
                style = value;
                glyphs = null;
            });
        }
    }

    /// <summary>The families the text is set in, in fallback order and all from one library, over its style's family; null (the default) for the style's. At least one.</summary>
    public IReadOnlyList<FontFamily>? Families
    {
        get
        {
            return families;
        }
        set
        {
            FontFamily[]? checkedFamilies = value == null ? null : TextFamilies.Check(value, nameof(Families));
            if (checkedFamilies == null ? families == null : families != null && checkedFamilies.AsSpan().SequenceEqual(families))
            {
                return;
            }
            Change(nameof(Families), Invalidation.Measure, () =>
            {
                families = checkedFamilies;
                glyphs = null;
            });
        }
    }

    /// <summary>The text's size in logical units, over its style's; null (the default) for the style's.</summary>
    public float? Size
    {
        get
        {
            return size;
        }
        set
        {
            if (value is float given && (!float.IsFinite(given) || given <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(Size), value, "A text size must be finite and positive.");
            }
            if (size != value)
            {
                Change(nameof(Size), Invalidation.Measure, () =>
                {
                    size = value;
                    glyphs = null;
                });
            }
        }
    }

    /// <summary>The text's weight, 1 to 1000, over its style's; null (the default) for the style's.</summary>
    public float? Weight
    {
        get
        {
            return weight;
        }
        set
        {
            if (value is float given && (!float.IsFinite(given) || given < 1 || given > 1000))
            {
                throw new ArgumentOutOfRangeException(nameof(Weight), value, "A font weight is between 1 and 1000.");
            }
            if (weight != value)
            {
                Change(nameof(Weight), Invalidation.Measure, () =>
                {
                    weight = value;
                    glyphs = null;
                });
            }
        }
    }

    /// <summary>The text's colour (straight alpha), over everything else; null (the default) for its own <see cref="Style"/>'s colour, else the ink its node inherits (<see cref="Node.InheritedInk"/>), else its inherited style's colour.</summary>
    public Color? Color
    {
        get
        {
            return color;
        }
        set
        {
            Set(ref color, value, Invalidation.Paint, nameof(Color));
        }
    }

    /// <summary>The colour drawn behind selected text.</summary>
    public Color SelectionColor
    {
        get
        {
            return selectionColor;
        }
        set
        {
            Set(ref selectionColor, value, Invalidation.Paint, nameof(SelectionColor));
        }
    }

    /// <summary>The caret's colour; null (the default) for the text's.</summary>
    public Color? CaretColor
    {
        get
        {
            return caretColor;
        }
        set
        {
            Set(ref caretColor, value, Invalidation.Paint, nameof(CaretColor));
        }
    }

    /// <summary>The user editing the field, or null.</summary>
    public UiUser? Editor
    {
        get
        {
            return editor;
        }
    }

    /// <summary>What the field shows as its text: the session's text while a user edits it, otherwise <see cref="Text"/>. Composition in progress isn't part of it.</summary>
    public string Shown
    {
        get
        {
            return editor != null ? buffer : Text.Value;
        }
    }

    /// <summary>The selection while a user edits the field (start and end as UTF-16 indices, equal for a caret), or null.</summary>
    public (int Start, int End)? Selection
    {
        get
        {
            return editor != null ? (Math.Min(anchor, focus), Math.Max(anchor, focus)) : null;
        }
    }

    /// <summary>The composition in progress while a user edits the field: what the IME shows at the caret, not yet part of the text.</summary>
    public string Preedit
    {
        get
        {
            return preedit;
        }
    }

    /// <summary>Replaces the text from code. Unedited, it is the same as writing <see cref="Text"/>. While a user edits the field it applies at once to what they see, drops any composition (resetting the IME, so it never lands in the new text) and puts the caret where <paramref name="caret"/> says; it is an undo step of its own, skips the filter, and is never cut to <see cref="MaxLength"/>.</summary>
    public void SetText(string text, TextCaretPolicy caret)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!Enum.IsDefined(caret))
        {
            throw new ArgumentOutOfRangeException(nameof(caret), caret, "Not a TextCaretPolicy.");
        }
        if (editor == null)
        {
            Text.Value = text;
            return;
        }
        PushUndo();
        lastGroup = EditGroup.None;
        (int newAnchor, int newFocus) = caret switch
        {
            TextCaretPolicy.End => (text.Length, text.Length),
            TextCaretPolicy.SelectAll => (0, text.Length),
            _ => (Boundary(text, anchor), Boundary(text, focus)),
        };
        preedit = "";
        editor.RestartTextInput();
        Apply(text, newAnchor, newFocus);
    }

    /// <inheritdoc/>
    public override Type? SlotType
    {
        get
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public override bool MeasuresWithoutChildren
    {
        get
        {
            return true;
        }
    }

    /// <inheritdoc/>
    public override bool ClipsContent
    {
        get
        {
            return !multiline;
        }
    }

    /// <inheritdoc/>
    public override InputBehavior? Behavior
    {
        get
        {
            return behavior;
        }
    }

    /// <inheritdoc/>
    public override Extent MeasureWidth(MeasureContext context)
    {
        (float min, float max) = Library.Measure(Display, SetFamilies, Shaping);
        // A line can shrink to an em and scroll; a paragraph wraps down to its widest word.
        float least = multiline ? min : Math.Min(TextSize, max);
        return new Extent(least, Math.Max(least, max + CaretWidth));
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        TextMetrics line = Library.Break(" ", SetFamilies, Shaping, 1000);
        if (!multiline || Display.Length == 0)
        {
            return new ExtentHeight(line.Height, line.Height, line.FirstBaseline);
        }
        TextMetrics metrics = Library.Break(Display, SetFamilies, Shaping, width + Lengths.FitSlack);
        float height = Math.Max(line.Height, metrics.Height);
        return new ExtentHeight(height, height, metrics.FirstBaseline);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        if (context.ChildCount > 0)
        {
            Log.ErrorOnce($"UI layout: node {context.NodeId} is a text field, which has no place for children; they stay unplaced.", "ui", this);
        }
        for (int index = 0; index < context.ChildCount; index++)
        {
            context.Child(index).Skip();
        }
        viewWidth = size.X;
    }

    /// <inheritdoc/>
    public override Semantics? Describe()
    {
        return new Semantics
        {
            Role = multiline ? SemanticRole.MultilineTextInput : SemanticRole.TextInput,
            Value = Shown,
            Selection = editor != null ? new SemanticSelection(anchor, focus) : null,
        };
    }

    /// <inheritdoc/>
    public override void Paint(PaintContext context, Vector2F size)
    {
        string display = Display;
        bool rtl = Rtl;
        float width = PlaceWidth(display, size.X);
        // A cache of a pure function of the display text, its style, the width and direction, so filling it changes nothing observable.
        TextSetting setting = Setting;
        if (glyphs == null || glyphs.Display != display || glyphs.Width != width || glyphs.Rtl != rtl || glyphs.Setting != setting)
        {
            glyphs = new GlyphCache(display, width, rtl, setting, setting.Library.Glyphs(display, setting.Families, setting.Style, width, TextAlign.Start, rtl));
        }
        Color ink = setting.Ink(color, context.Node);
        Vector2F shift = new Vector2F(-ShownScroll(display, size.X) - Slack(rtl), 0);
        if (editor != null)
        {
            (int start, int end) = DisplaySelection();
            if (start != end)
            {
                foreach (TextBox box in Library.SelectionBoxes(display, SetFamilies, Shaping, width, TextAlign.Start, rtl, start, end))
                {
                    context.Box(Rect(box, shift), selectionColor, 0, 0, default);
                }
            }
        }
        context.Glyphs(shift, setting.Library, setting.Style.Size, glyphs.Glyphs, ink);
        if (editor == null)
        {
            return;
        }
        if (preedit.Length > 0)
        {
            // The composition is underlined, where the IME's text sits in the line.
            int at = Math.Min(anchor, focus);
            float thickness = Math.Max(1, setting.Style.Size / 16);
            foreach (TextBox box in Library.SelectionBoxes(display, SetFamilies, Shaping, width, TextAlign.Start, rtl, at, at + preedit.Length))
            {
                Rect2F under = Rect(box, shift);
                context.Box(new Rect2F(new Vector2F(under.Min.X, under.Max.Y - thickness), under.Max), ink, 0, 0, default);
            }
        }
        TextBox caret = CaretBox(display, width, rtl);
        Rect2F at2 = Rect(caret, shift);
        context.Box(new Rect2F(at2.Min, new Vector2F(at2.Min.X + CaretWidth, at2.Max.Y)), caretColor ?? ink, 0, 0, default);
    }

    // ---------- Layout of the shown text

    // The text's setting, from its overrides over its style, its node's inherited one, or the theme's.
    private TextSetting Setting
    {
        get
        {
            Node node = Owner ?? throw new InvalidOperationException("UI text field: laid out with no node.");
            return TextSetting.Resolve(node, style, families, size, weight);
        }
    }

    private FontLibrary Library
    {
        get
        {
            return Setting.Library;
        }
    }

    private FontFamily[] SetFamilies
    {
        get
        {
            return Setting.Families;
        }
    }

    private TextStyle Shaping
    {
        get
        {
            return Setting.Style;
        }
    }

    private float TextSize
    {
        get
        {
            return Setting.Style.Size;
        }
    }

    private float CaretWidth
    {
        get
        {
            return Math.Max(1, TextSize / 12);
        }
    }

    private bool Rtl
    {
        get
        {
            return Owner != null && Owner.EffectiveDirection == Direction.Rtl;
        }
    }

    // The text as drawn: the session's text with the composition at the selection's start, or the committed value.
    private string Display
    {
        get
        {
            if (editor == null)
            {
                return Text.Value;
            }
            if (preedit.Length == 0)
            {
                return buffer;
            }
            int at = Math.Min(anchor, focus);
            return buffer.Substring(0, at) + preedit + buffer.Substring(at);
        }
    }

    // The selection, as indices into the session's text; a composition shows at its start, and only ever with the selection collapsed.
    private (int Start, int End) DisplaySelection()
    {
        return (Math.Min(anchor, focus), Math.Max(anchor, focus));
    }

    private TextCaret DisplayCaret()
    {
        if (preedit.Length > 0)
        {
            return new TextCaret((uint)(Math.Min(anchor, focus) + preeditCursor), TextAffinity.Downstream);
        }
        return new TextCaret((uint)focus, affinity);
    }

    // A paragraph wraps at the field's width; a line is laid out at least as wide as its text, so it never wraps, and scrolls instead.
    private float PlaceWidth(string display, float contentWidth)
    {
        if (multiline)
        {
            return contentWidth + Lengths.FitSlack;
        }
        return Math.Max(contentWidth, Library.Measure(display, SetFamilies, Shaping).Max) + Lengths.FitSlack;
    }

    // Lines laid out a hair wider than the field align their start to its right edge in right-to-left text, which moves them back by the slack.
    private static float Slack(bool rtl)
    {
        return rtl ? Lengths.FitSlack : 0;
    }

    // The scroll a line is drawn at: as far as the session scrolled it, never past its text's end.
    private float ShownScroll(string display, float contentWidth)
    {
        if (multiline)
        {
            return 0;
        }
        return Math.Clamp(scrollX, 0, Math.Max(0, PlaceWidth(display, contentWidth) - contentWidth));
    }

    private TextBox CaretBox(string display, float width, bool rtl)
    {
        TextBox box = Library.CaretBox(display, SetFamilies, Shaping, width, TextAlign.Start, rtl, DisplayCaret());
        if (box.Height <= 0)
        {
            // An empty line has no glyph to take a height from.
            TextMetrics line = Library.Break(" ", SetFamilies, Shaping, 1000);
            return new TextBox(box.X, box.Y, 0, line.Height);
        }
        return box;
    }

    private static Rect2F Rect(TextBox box, Vector2F shift)
    {
        Vector2F min = new Vector2F(box.X, box.Y) + shift;
        return new Rect2F(min, min + new Vector2F(box.Width, box.Height));
    }

    // From a point in the node (logical, from its top-left) to the laid-out text's coordinates.
    private Vector2F ToText(Vector2F local)
    {
        Node node = Owner!;
        float left = Rtl ? node.EffectivePadding.End : node.EffectivePadding.Start;
        string display = Display;
        return new Vector2F(local.X - left + ShownScroll(display, viewWidth) + Slack(Rtl), local.Y - node.EffectivePadding.Top);
    }

    private Vector2F ContentOrigin
    {
        get
        {
            Node node = Owner!;
            return new Vector2F(Rtl ? node.EffectivePadding.End : node.EffectivePadding.Start, node.EffectivePadding.Top);
        }
    }

    // ---------- The session

    // Starts the user editing the field, if it can now (a press can't start it beneath a menu holding focus); false if not, which is expected.
    private bool Begin(UiUser user)
    {
        if (editor == user)
        {
            return true;
        }
        Node node = Owner!;
        if (node.Root.Input is not UiInput input || !input.TryBeginEditing(user, node, out _))
        {
            return false;
        }
        Started(user);
        return true;
    }

    // Takes up a session the user started: from the committed text, the caret at its end.
    private void Started(UiUser user)
    {
        if (editor == user)
        {
            return;
        }
        editor = user;
        buffer = Text.Value;
        startValue = buffer;
        anchor = buffer.Length;
        focus = buffer.Length;
        affinity = TextAffinity.Downstream;
        preedit = "";
        preferredX = null;
        undo.Clear();
        undoAt = 0;
        lastGroup = EditGroup.None;
        scrollX = 0;
        Repaint(Invalidation.Measure);
    }

    // The session ended: a commit keeps the user's text (a composition in progress with it), a cancel withdraws it. The value takes it as a user change, and only if it changed, so an untouched field never overwrites what the app wrote meanwhile.
    private void Ended(bool commit)
    {
        if (editor == null)
        {
            return;
        }
        if (commit && preedit.Length > 0)
        {
            CommitPreedit(preedit);
        }
        string kept = buffer;
        editor = null;
        preedit = "";
        undo.Clear();
        undoAt = 0;
        scrollX = 0;
        Repaint(Invalidation.Measure);
        if (commit && kept != startValue)
        {
            Text.Propose(kept);
        }
    }

    // ---------- Edits

    // A user edit: replaces [start, end) of the session's text with `insert`, through the single-line rule, the maximum length and the filter.
    private bool Replace(int start, int end, string insert, EditGroup group)
    {
        if (!multiline)
        {
            insert = insert.Replace('\n', ' ').Replace('\t', ' ');
        }
        if (maxLength is int limit)
        {
            int kept = Graphemes(buffer.Substring(0, start)) + Graphemes(buffer.Substring(end));
            insert = TakeGraphemes(insert, Math.Max(0, limit - kept));
            if (insert.Length == 0 && start == end)
            {
                return false;
            }
        }
        string proposed = buffer.Substring(0, start) + insert + buffer.Substring(end);
        TextEdit edit = new TextEdit(buffer, proposed, start, end - start, insert.Length);
        string? accepted = proposed;
        if (Filter != null)
        {
            accepted = Filter(edit);
            if (accepted == null)
            {
                return false;
            }
        }
        // A corrected text keeps the caret as far from its end as the edit left it.
        int caret = accepted == proposed ? start + insert.Length : Boundary(accepted, accepted.Length - (proposed.Length - (start + insert.Length)));
        bool merge = group != EditGroup.None && group == lastGroup && start == groupCaret && !(group == EditGroup.Typing && insert == " ");
        if (!merge)
        {
            PushUndo();
        }
        lastGroup = group;
        groupCaret = caret;
        if (group == EditGroup.DeletingBack)
        {
            groupCaret = start;
        }
        Apply(accepted, caret, caret);
        Edited?.Invoke(accepted == proposed ? edit : new TextEdit(edit.Before, accepted, 0, edit.Before.Length, accepted.Length));
        return true;
    }

    private void Apply(string text, int newAnchor, int newFocus)
    {
        bool textChanged = text != buffer;
        buffer = text;
        anchor = newAnchor;
        focus = newFocus;
        affinity = TextAffinity.Downstream;
        preferredX = null;
        CaretMoved(textChanged ? Invalidation.Measure : Invalidation.Paint);
    }

    private void CommitPreedit(string text)
    {
        preedit = "";
        (int start, int end) = DisplaySelection();
        Replace(start, end, text, EditGroup.None);
    }

    private void DeleteSelection()
    {
        (int start, int end) = DisplaySelection();
        Replace(start, end, "", EditGroup.None);
    }

    private void PushUndo()
    {
        undo.RemoveRange(undoAt, undo.Count - undoAt);
        undo.Add((buffer, anchor, focus));
        undoAt = undo.Count;
    }

    private void Undo(bool redo)
    {
        if (redo ? undoAt + 1 >= undo.Count : undoAt == 0)
        {
            return;
        }
        if (!redo && undoAt == undo.Count)
        {
            // The present goes on the stack, so redo can come back to it.
            undo.Add((buffer, anchor, focus));
        }
        undoAt += redo ? 1 : -1;
        (string text, int newAnchor, int newFocus) = undo[undoAt];
        lastGroup = EditGroup.None;
        Apply(text, newAnchor, newFocus);
    }

    // An index clamped to the text and moved off the middle of a surrogate pair, where no caret can be.
    private static int Boundary(string text, int index)
    {
        index = Math.Clamp(index, 0, text.Length);
        return index > 0 && index < text.Length && char.IsLowSurrogate(text[index]) ? index - 1 : index;
    }

    private static int Graphemes(string text)
    {
        return new StringInfo(text).LengthInTextElements;
    }

    private static string TakeGraphemes(string text, int count)
    {
        StringInfo info = new StringInfo(text);
        return count >= info.LengthInTextElements ? text : info.SubstringByTextElements(0, count);
    }

    // ---------- Caret

    private TextCaret Move(TextCaret from, TextMotion motion)
    {
        string display = buffer;
        float width = PlaceWidth(display, viewWidth);
        return Library.Move(display, SetFamilies, Shaping, width, TextAlign.Start, Rtl, from, motion, preferredX ?? 0);
    }

    private void MoveCaret(TextMotion motion, bool extend)
    {
        (int start, int end) = DisplaySelection();
        if (!extend && start != end && (motion == TextMotion.Left || motion == TextMotion.Right))
        {
            // A selection collapses to the side the arrow points to, as text editors do.
            int side = (motion == TextMotion.Left) != Rtl ? start : end;
            SetCaret(side, side, TextAffinity.Downstream, keepPreferred: false);
            return;
        }
        bool vertical = motion == TextMotion.Up || motion == TextMotion.Down;
        if (vertical && preferredX == null)
        {
            preferredX = CaretBox(buffer, PlaceWidth(buffer, viewWidth), Rtl).X;
        }
        TextCaret to = Move(new TextCaret((uint)focus, affinity), motion);
        SetCaret(extend ? anchor : (int)to.Index, (int)to.Index, to.Affinity, keepPreferred: vertical);
    }

    private void SetCaret(int newAnchor, int newFocus, TextAffinity newAffinity, bool keepPreferred)
    {
        anchor = newAnchor;
        focus = newFocus;
        affinity = newAffinity;
        if (!keepPreferred)
        {
            preferredX = null;
        }
        lastGroup = EditGroup.None;
        CaretMoved(Invalidation.Paint);
    }

    // After the caret or text changed: a line scrolls to keep the caret in view, a paragraph asks the layouts around it to.
    private void CaretMoved(Invalidation invalidation)
    {
        Node? node = Owner;
        if (node == null || !node.IsPlaced)
        {
            Repaint(invalidation);
            return;
        }
        string display = Display;
        float width = PlaceWidth(display, viewWidth);
        TextBox caret = CaretBox(display, width, Rtl);
        float x = caret.X - Slack(Rtl);
        if (!multiline)
        {
            float scroll = scrollX;
            if (x < scroll)
            {
                scroll = x;
            }
            else if (x + CaretWidth > scroll + viewWidth)
            {
                scroll = x + CaretWidth - viewWidth;
            }
            scrollX = Math.Max(0, scroll);
        }
        else
        {
            Vector2F at = ContentOrigin + new Vector2F(x, caret.Y);
            UiInput.Reveal(node, new Rect2F(at, at + new Vector2F(CaretWidth, caret.Height)));
        }
        Repaint(invalidation);
    }

    private void Repaint(Invalidation invalidation)
    {
        Change("editing", invalidation, () => glyphs = null);
    }

    private TextEditView? View(UiUser user)
    {
        if (editor != user)
        {
            return null;
        }
        string display = Display;
        float width = PlaceWidth(display, viewWidth);
        TextBox caret = CaretBox(display, width, Rtl);
        Vector2F at = ContentOrigin + new Vector2F(caret.X - ShownScroll(display, viewWidth) - Slack(Rtl), caret.Y);
        (int start, int end) = DisplaySelection();
        return new TextEditView(buffer, start, end, new Rect2F(at, at + new Vector2F(CaretWidth, caret.Height)));
    }

    // ---------- Input

    private void EditingKey(KeyInput input)
    {
        KeyEventData key = input.Key;
        // Tab is navigation's: it moves focus, which ends the session.
        if (key.Code == KeyCode.Tab)
        {
            return;
        }
        input.Use();
        if (!key.Pressed)
        {
            return;
        }
        bool shift = (key.Modifiers & KeyModifiers.Shift) != 0;
        bool command = key.IsCommand;
        if (preedit.Length > 0)
        {
            // The IME's while it composes; a platform that passes keys through anyway gets nothing done twice.
            return;
        }
        if (command)
        {
            // Only undo and redo repeat: holding Ctrl+C copies once.
            if (key.Repeat && key.ShortcutCode != KeyCode.KeyZ && key.ShortcutCode != KeyCode.KeyY)
            {
                return;
            }
            switch (key.ShortcutCode)
            {
                case KeyCode.KeyA:
                    SetCaret(0, buffer.Length, TextAffinity.Downstream, keepPreferred: false);
                    return;
                case KeyCode.KeyZ:
                    Undo(redo: shift);
                    return;
                case KeyCode.KeyY:
                    Undo(redo: true);
                    return;
                case KeyCode.KeyC:
                case KeyCode.KeyX:
                    {
                        (int start, int end) = DisplaySelection();
                        if (start == end)
                        {
                            return;
                        }
                        if (Clipboard() is IUiClipboard clipboard)
                        {
                            clipboard.Write(buffer.Substring(start, end - start));
                            if (key.ShortcutCode == KeyCode.KeyX)
                            {
                                DeleteSelection();
                            }
                        }
                        return;
                    }
                case KeyCode.KeyV:
                    Clipboard()?.RequestPaste();
                    return;
            }
        }
        switch (key.Code)
        {
            case KeyCode.Escape:
                input.User.EndEditing(commit: false);
                return;
            case KeyCode.Enter:
            case KeyCode.NumpadEnter:
                if (multiline && !command)
                {
                    (int start, int end) = DisplaySelection();
                    Replace(start, end, "\n", EditGroup.None);
                }
                else if (!key.Repeat)
                {
                    input.User.EndEditing(commit: true);
                }
                return;
            case KeyCode.Backspace:
            case KeyCode.Delete:
                {
                    bool back = key.Code == KeyCode.Backspace;
                    (int start, int end) = DisplaySelection();
                    if (start != end)
                    {
                        DeleteSelection();
                        return;
                    }
                    TextMotion motion = command ? (back ? TextMotion.WordBackward : TextMotion.WordForward) : back ? TextMotion.DeleteBackward : TextMotion.DeleteForward;
                    int other = (int)Move(new TextCaret((uint)focus, affinity), motion).Index;
                    if (other != focus)
                    {
                        Replace(Math.Min(focus, other), Math.Max(focus, other), "", back ? EditGroup.DeletingBack : EditGroup.DeletingForward);
                    }
                    return;
                }
            case KeyCode.ArrowLeft:
                MoveCaret(command ? TextMotion.WordLeft : TextMotion.Left, shift);
                return;
            case KeyCode.ArrowRight:
                MoveCaret(command ? TextMotion.WordRight : TextMotion.Right, shift);
                return;
            case KeyCode.ArrowUp:
                if (multiline)
                {
                    MoveCaret(TextMotion.Up, shift);
                }
                else
                {
                    SetCaret(shift ? anchor : 0, 0, TextAffinity.Downstream, keepPreferred: false);
                }
                return;
            case KeyCode.ArrowDown:
                if (multiline)
                {
                    MoveCaret(TextMotion.Down, shift);
                }
                else
                {
                    SetCaret(shift ? anchor : buffer.Length, buffer.Length, TextAffinity.Downstream, keepPreferred: false);
                }
                return;
            case KeyCode.Home:
                if (command)
                {
                    SetCaret(shift ? anchor : 0, 0, TextAffinity.Downstream, keepPreferred: false);
                }
                else
                {
                    MoveCaret(TextMotion.LineStart, shift);
                }
                return;
            case KeyCode.End:
                if (command)
                {
                    SetCaret(shift ? anchor : buffer.Length, buffer.Length, TextAffinity.Downstream, keepPreferred: false);
                }
                else
                {
                    MoveCaret(TextMotion.LineEnd, shift);
                }
                return;
        }
    }

    // The context's clipboard; none (no bridge gave one) is reported once, since copy and paste then do nothing.
    private IUiClipboard? Clipboard()
    {
        IUiClipboard? clipboard = Owner?.Root.Input?.Clipboard;
        if (clipboard == null)
        {
            Log.WarnOnce("UI: a text field's copy, cut or paste found no clipboard (UiInput.Clipboard, which a UiWindowInput bridge supplies), so it did nothing.", "ui", this);
        }
        return clipboard;
    }

    private void TextArrived(TextEntry input)
    {
        if (editor != input.User)
        {
            return;
        }
        switch (input.Kind)
        {
            case TextEntryKind.Insert:
                {
                    if (input.Insert.Kind == TextInsertKind.Composed)
                    {
                        CommitPreedit(input.Insert.Text);
                        return;
                    }
                    (int start, int end) = DisplaySelection();
                    Replace(start, end, input.Insert.Text, input.Insert.Kind == TextInsertKind.Typed && start == end ? EditGroup.Typing : EditGroup.None);
                    return;
                }
            case TextEntryKind.Preedit:
                {
                    if (preedit.Length == 0 && input.Preedit.Text.Length > 0)
                    {
                        // A composition replaces the selection, as typing would; a filter refusing that still leaves the composition at the selection's start, with the selection gone.
                        (int start, int end) = DisplaySelection();
                        if (start != end)
                        {
                            DeleteSelection();
                        }
                        (start, _) = DisplaySelection();
                        anchor = start;
                        focus = start;
                    }
                    preedit = input.Preedit.Text;
                    preeditCursor = input.Preedit.HasCursor ? input.Preedit.CursorEnd : preedit.Length;
                    CaretMoved(Invalidation.Measure);
                    return;
                }
            case TextEntryKind.Delete:
                {
                    (int start, int end) = DisplaySelection();
                    if (start != end)
                    {
                        DeleteSelection();
                        return;
                    }
                    bool back = input.Delete.Direction == TextDeleteDirection.Backward;
                    int other = (int)Move(new TextCaret((uint)focus, affinity), back ? TextMotion.DeleteBackward : TextMotion.DeleteForward).Index;
                    if (other != focus)
                    {
                        Replace(Math.Min(focus, other), Math.Max(focus, other), "", back ? EditGroup.DeletingBack : EditGroup.DeletingForward);
                    }
                    return;
                }
        }
    }

    private TextCaret HitText(Vector2F local)
    {
        string display = buffer;
        Vector2F at = ToText(local);
        return Library.Hit(display, SetFamilies, Shaping, PlaceWidth(display, viewWidth), TextAlign.Start, Rtl, at.X, at.Y);
    }

    private TextSpan SpanAt(Vector2F local, bool line)
    {
        string display = buffer;
        Vector2F at = ToText(local);
        float width = PlaceWidth(display, viewWidth);
        return line ? Library.LineAt(display, SetFamilies, Shaping, width, TextAlign.Start, Rtl, at.X, at.Y) : Library.WordAt(display, SetFamilies, Shaping, width, TextAlign.Start, Rtl, at.X, at.Y);
    }

    private sealed class FieldBehavior : InputBehavior
    {
        private readonly LayoutTextField field;
        // A drag selecting text: the pointer, and the span the press selected (a word or a line after a double or triple click, which the drag extends by).
        private Pointer? dragging;
        private (int Start, int End) pressSpan;
        private int clicks;

        public FieldBehavior(LayoutTextField field)
        {
            this.field = field;
        }

        public override void Press(PointerPress press)
        {
            if (press.Button != MouseButton.Left || !press.Pointer.User.TypesText || field.editor != null && field.editor != press.Pointer.User)
            {
                return;
            }
            if (press.Node.Focusable != Focusable.NavigationAndPress)
            {
                Log.ErrorOnce($"UI: text field node {press.Node.Id} isn't focusable by press (Focusable.NavigationAndPress), so it can't be edited; set it on the field's node.", "ui", field);
                return;
            }
            if (!field.Begin(press.Pointer.User))
            {
                return;
            }
            press.Claim();
            if (field.preedit.Length > 0)
            {
                // A click mid-composition commits it first, as the IME would.
                field.CommitPreedit(field.preedit);
            }
            clicks = press.ClickCount;
            dragging = press.Pointer;
            if (clicks >= 2)
            {
                TextSpan span = field.SpanAt(press.LocalPosition, line: clicks >= 3);
                pressSpan = ((int)span.Start, (int)span.End);
                field.SetCaret(pressSpan.Start, pressSpan.End, TextAffinity.Upstream, keepPreferred: false);
                return;
            }
            TextCaret caret = field.HitText(press.LocalPosition);
            bool extend = (press.Modifiers & KeyModifiers.Shift) != 0;
            pressSpan = ((int)caret.Index, (int)caret.Index);
            field.SetCaret(extend ? field.anchor : (int)caret.Index, (int)caret.Index, caret.Affinity, keepPreferred: false);
        }

        public override void Moved(PointerMotion motion)
        {
            if (!motion.Interaction || motion.Pointer != dragging || field.editor == null || field.preedit.Length > 0)
            {
                return;
            }
            if (clicks >= 2)
            {
                TextSpan span = field.SpanAt(motion.LocalPosition, line: clicks >= 3);
                bool before = span.Start < pressSpan.Start;
                field.SetCaret(before ? pressSpan.End : pressSpan.Start, before ? (int)span.Start : (int)span.End, TextAffinity.Downstream, keepPreferred: false);
                return;
            }
            TextCaret caret = field.HitText(motion.LocalPosition);
            field.SetCaret(pressSpan.Start, (int)caret.Index, caret.Affinity, keepPreferred: false);
        }

        public override void Ended(PointerEnd end)
        {
            if (end.Pointer == dragging)
            {
                dragging = null;
            }
        }

        public override void Key(KeyInput input)
        {
            if (field.editor == input.User)
            {
                field.EditingKey(input);
                return;
            }
            // Typing a character into a focused field starts editing it, and the text that follows goes in. Space is Accept's.
            KeyEventData key = input.Key;
            if (field.editor == null && key.Pressed && !key.Repeat && input.User.TypesText && input.User.Focused == input.Node && key.Character.Value > ' ' && !key.IsCommand && field.Begin(input.User))
            {
                input.Use();
            }
        }

        public override void Navigate(NavInput nav)
        {
            if (nav.Action != NavAction.Accept || field.editor != null || !nav.User.TypesText)
            {
                return;
            }
            nav.Use();
            if (nav.Phase == NavPhase.Released && !nav.Cancelled)
            {
                field.Begin(nav.User);
            }
        }

        public override void FocusChanged(FocusChange change)
        {
            if (change.Gained && (change.Cause == FocusCause.Sequential || change.Cause == FocusCause.Assistive) && field.editor == null && change.User.TypesText && change.User.Focused == change.Node)
            {
                field.Begin(change.User);
            }
        }

        public override void EditingChanged(EditingChange change)
        {
            if (change.Started)
            {
                // A session started from code (UiUser.BeginEditing) is taken up here; one the field started is already under way.
                if (change.User.Editing == change.Node)
                {
                    field.Started(change.User);
                }
                return;
            }
            if (field.editor == change.User)
            {
                field.Ended(change.Commit);
            }
        }

        public override void Text(TextEntry input)
        {
            field.TextArrived(input);
        }

        public override TextEditView? EditView(UiUser user)
        {
            return field.View(user);
        }

        public override void Assist(SemanticRequest request)
        {
            if (request.Action != SemanticAction.SetValue)
            {
                return;
            }
            // Assistive tech setting the value is the user's edit, through the rules typing obeys (the filter, the maximum length, a single line), in a session it starts if none is under way, as focusing the field from assistive tech would.
            if (field.editor == null && !field.Begin(request.User) || field.editor != request.User)
            {
                return;
            }
            request.Use();
            field.Replace(0, field.buffer.Length, request.Text, EditGroup.None);
        }
    }
}
