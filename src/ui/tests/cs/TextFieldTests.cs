using System;
using System.Collections.Generic;
using System.Text;
using Buckminster.Input;
using Buckminster.Text;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

// A text field on the input rig, and the platform's half of typing: a key goes down (with its character), its text follows, and it comes up.
internal sealed class UiFieldRig : IDisposable
{
    public UiFieldRig(bool navigation = false)
    {
        Fonts = new FontLibrary();
        Rig = new UiInputRig();
        Rig.Layer.Navigation = navigation;
        Node = Rig.Box(Rig.Page, 0, 0, 150, 30);
        Node.Focusable = Focusable.NavigationAndPress;
        Field = new LayoutTextField("") { Families = [Fonts.Default] };
        Node.Layout = Field;
        Rig.Layout();
    }

    public FontLibrary Fonts { get; }

    public UiInputRig Rig { get; }

    public Node Node { get; }

    public LayoutTextField Field { get; }

    public UiInput Input
    {
        get
        {
            return Rig.Input;
        }
    }

    public UiUser User
    {
        get
        {
            return Rig.Input.PrimaryUser;
        }
    }

    public ulong Session
    {
        get
        {
            return Input.TextInputOf(User)?.Session ?? 0;
        }
    }

    public InputResult KeyDown(KeyCode code, char character = '\0', KeyModifiers modifiers = KeyModifiers.None)
    {
        return Input.Key(User, new KeyEventData(code, new Rune(character), pressed: true, repeat: false, cancelled: false, modifiers));
    }

    public InputResult KeyUp(KeyCode code, char character = '\0')
    {
        return Input.Key(User, new KeyEventData(code, new Rune(character), pressed: false, repeat: false, cancelled: false, KeyModifiers.None));
    }

    public void Tap(KeyCode code, KeyModifiers modifiers = KeyModifiers.None)
    {
        KeyDown(code, '\0', modifiers);
        KeyUp(code);
    }

    // Each letter as a keyboard types it: the key, then its text, then the release.
    public void Type(string text)
    {
        foreach (char letter in text)
        {
            KeyCode code = char.IsAsciiLetter(letter) ? (KeyCode)((uint)KeyCode.KeyA + (uint)(char.ToLowerInvariant(letter) - 'a')) : KeyCode.Space;
            KeyDown(code, char.ToLowerInvariant(letter));
            Input.TextInsert(User, new TextInsertEventData(letter.ToString(), TextInsertKind.Typed, Session));
            KeyUp(code, char.ToLowerInvariant(letter));
        }
    }

    public InputResult Insert(string text, TextInsertKind kind)
    {
        return Input.TextInsert(User, new TextInsertEventData(text, kind, Session));
    }

    public InputResult Compose(string text)
    {
        return Input.TextPreedit(User, new TextPreeditEventData(text, hasCursor: false, 0, 0, Session));
    }

    // Past the end of any text the tests type, and a second apart, so clicks never count as a double click.
    public void Click(float x = 140, float y = 10)
    {
        Input.Update(Input.Time + 1);
        Rig.Press(x, y);
        Rig.Release(x, y);
    }

    public void Dispose()
    {
        Fonts.Dispose();
    }
}

internal sealed class UiClipboardFake : IUiClipboard
{
    public List<string> Written { get; } = new List<string>();

    public int PasteRequests { get; private set; }

    public void Write(string text)
    {
        Written.Add(text);
    }

    public void RequestPaste()
    {
        PasteRequests++;
    }
}

[TestFixture]
public class UiTextFieldTests : UiInputFixture
{
    [Test]
    public void FocusAlone_DoesntEdit_ButAPressAcceptTabOrTypingDoes()
    {
        using UiFieldRig rig = new UiFieldRig(navigation: true);
        rig.Input.Update(0);
        Assert.That(rig.User.Focused, Is.SameAs(rig.Node), "the menu's invariant focused it");
        Assert.That(rig.User.Editing, Is.Null, "focus alone doesn't edit, so a menu opening onto a field doesn't turn on the IME");
        rig.Tap(KeyCode.Enter);
        Assert.That(rig.User.Editing, Is.SameAs(rig.Node), "Accept edits");
        rig.Tap(KeyCode.Enter);
        Assert.That(rig.User.Editing, Is.Null, "Enter on a line commits");
        rig.Type("h");
        Assert.That(rig.User.Editing, Is.SameAs(rig.Node), "typing into a focused field edits it");
        Assert.That(rig.Field.Shown, Is.EqualTo("h"), "and the first character goes in");
        rig.User.EndEditing(commit: true);
        rig.Click();
        Assert.That(rig.User.Editing, Is.SameAs(rig.Node), "a press edits");
    }

    [Test]
    public void TabIntoAField_Edits_AndTypingStraightAfterLosesNothing()
    {
        using UiFieldRig rig = new UiFieldRig(navigation: true);
        Node before = rig.Rig.Button(rig.Rig.Page, "before", 0, 100);
        rig.Rig.Layout();
        rig.User.Focus(before);
        rig.Input.Update(0);
        // One pump: Shift+Tab back to the field, then the text the platform stamped with the session before it.
        rig.Tap(KeyCode.Tab, KeyModifiers.Shift);
        rig.Input.TextInsert(rig.User, new TextInsertEventData("a", TextInsertKind.Typed, 0));
        Assert.That(rig.User.Editing, Is.SameAs(rig.Node));
        Assert.That(rig.Field.Shown, Is.EqualTo("a"));
        rig.Tap(KeyCode.Tab);
        Assert.That(rig.User.Editing, Is.Null, "Tab commits and moves on");
        Assert.That(rig.Field.Text.Value, Is.EqualTo("a"));
        rig.Tap(KeyCode.ArrowUp);
        Assert.That(rig.User.Focused, Is.SameAs(rig.Node));
        Assert.That(rig.User.Editing, Is.Null, "arrows reach a field without editing it");
    }

    [Test]
    public void AnEditingField_TakesEveryKeyButTab_SoNoGameBindingFires()
    {
        using UiFieldRig rig = new UiFieldRig();
        rig.Click();
        Assert.That(rig.KeyDown(KeyCode.KeyW, 'w'), Is.EqualTo(InputResult.Used));
        Assert.That(rig.KeyUp(KeyCode.KeyW, 'w'), Is.EqualTo(InputResult.Used));
        Assert.That(rig.KeyDown(KeyCode.F5), Is.EqualTo(InputResult.Used));
        Assert.That(rig.KeyUp(KeyCode.F5), Is.EqualTo(InputResult.Used));
        // Text with nothing editing is the game's.
        rig.User.EndEditing(commit: true);
        Assert.That(rig.Insert("x", TextInsertKind.Typed), Is.EqualTo(InputResult.Unused));
    }

    [Test]
    public void Escape_GoesToTheComposition_ThenCancels_ThenIsTheGames()
    {
        using UiFieldRig rig = new UiFieldRig();
        rig.Field.Text.Value = "keep";
        rig.Click();
        rig.Type("x");
        rig.Compose("に");
        Assert.That(rig.KeyDown(KeyCode.Escape), Is.EqualTo(InputResult.Used));
        rig.KeyUp(KeyCode.Escape);
        Assert.That(rig.User.Editing, Is.SameAs(rig.Node), "the IME's Escape");
        rig.Compose("");
        rig.Tap(KeyCode.Escape);
        Assert.That(rig.User.Editing, Is.Null);
        Assert.That(rig.Field.Text.Value, Is.EqualTo("keep"), "a cancel withdraws the user's text");
        Assert.That(rig.KeyDown(KeyCode.Escape), Is.EqualTo(InputResult.Unused));
    }

    [Test]
    public void TheValue_TakesTheUsersTextAtCommit_AndOnlyIfTheyChangedIt()
    {
        using UiFieldRig rig = new UiFieldRig();
        List<string> userChanges = new List<string>();
        rig.Field.Text.UserChanged = (value, revision) => userChanges.Add(value);
        rig.Field.Text.Value = "start";
        rig.Click();
        // The app writes mid-session (a sim echoing late): what the user sees doesn't move.
        rig.Field.Text.Value = "app";
        Assert.That(rig.Field.Shown, Is.EqualTo("start"));
        rig.User.EndEditing(commit: true);
        Assert.That(rig.Field.Text.Value, Is.EqualTo("app"), "an untouched session never overwrites the app");
        rig.Click();
        rig.Type("!");
        Assert.That(rig.Field.Text.Value, Is.EqualTo("app"), "nothing reaches the value until the commit");
        rig.Tap(KeyCode.Enter);
        Assert.That(rig.Field.Text.Value, Is.EqualTo("app!"));
        Assert.That(userChanges, Is.EqualTo(new[] { "app!" }));
    }

    [Test]
    public void SetText_ReplacesTheSessionsText_DropsTheComposition_AndStartsANewSession()
    {
        using UiFieldRig rig = new UiFieldRig();
        rig.Click();
        rig.Type("hello");
        rig.Tap(KeyCode.Enter);
        // Chat: Enter sends; the app clears the field and editing goes on.
        rig.Click();
        rig.Compose("ㅎ");
        ulong before = rig.Session;
        rig.Field.SetText("", TextCaretPolicy.End);
        Assert.That(rig.Field.Preedit, Is.Empty);
        Assert.That(rig.Session, Is.Not.EqualTo(before));
        // The old composition's late commit is dropped; typing straight on isn't.
        Assert.That(rig.Input.TextInsert(rig.User, new TextInsertEventData("한", TextInsertKind.Composed, before)), Is.EqualTo(InputResult.Used));
        rig.Input.TextInsert(rig.User, new TextInsertEventData("x", TextInsertKind.Typed, before));
        Assert.That(rig.Field.Shown, Is.EqualTo("x"));
    }

    [Test]
    public void FocusLeaving_CommitsTheComposition_AndRemovalOrDisablingEndsTheSession()
    {
        using UiFieldRig rig = new UiFieldRig();
        Node other = rig.Rig.Button(rig.Rig.Page, "other", 0, 100);
        rig.Rig.Layout();
        rig.Click();
        rig.Compose("한");
        rig.User.Focus(other);
        rig.Input.Update(rig.Input.Time);
        Assert.That(rig.User.Editing, Is.Null);
        Assert.That(rig.Field.Text.Value, Is.EqualTo("한"), "the last syllable isn't lost");
        rig.Click();
        rig.Type("x");
        rig.Node.Enabled = false;
        rig.Input.Update(rig.Input.Time);
        Assert.That(rig.User.Editing, Is.Null);
        Assert.That(rig.Field.Text.Value, Is.EqualTo("한x"), "the user's work is kept whatever took it away");
    }

    [Test]
    public void TheFilter_SeesCommittedTextOnly_AndCanRefuseOrCorrect()
    {
        using UiFieldRig rig = new UiFieldRig();
        List<string> seen = new List<string>();
        rig.Field.Filter = edit =>
        {
            seen.Add(edit.After);
            return edit.After.Contains('!') ? null : edit.After.ToUpperInvariant();
        };
        rig.Click();
        rig.Type("ab!");
        rig.Compose("に");
        rig.Compose("にほ");
        rig.Insert("日本", TextInsertKind.Composed);
        Assert.That(seen, Is.EqualTo(new[] { "a", "Ab", "AB!", "AB日本" }), "composition never reaches the filter");
        Assert.That(rig.Field.Shown, Is.EqualTo("AB日本"));
    }

    [Test]
    public void MaxLength_CountsWholeClusters_AndAPasteOnALineLosesItsLineBreaks()
    {
        using UiFieldRig rig = new UiFieldRig();
        rig.Field.MaxLength = 4;
        rig.Click();
        rig.Insert("ab", TextInsertKind.Typed);
        rig.Insert("👍🏽cd", TextInsertKind.Composed);
        Assert.That(rig.Field.Shown, Is.EqualTo("ab👍🏽c"), "the thumbs-up counts one, and isn't split");
        rig.Field.SetText("", TextCaretPolicy.End);
        rig.Field.MaxLength = null;
        rig.Insert("one\ntwo", TextInsertKind.Pasted);
        Assert.That(rig.Field.Shown, Is.EqualTo("one two"));
    }

    [Test]
    public void Undo_GroupsTyping_KeepsAPasteAndACompositionWhole_AndEndsWithTheSession()
    {
        using UiFieldRig rig = new UiFieldRig();
        rig.Click();
        rig.Type("ab cd");
        rig.Insert("PASTE", TextInsertKind.Pasted);
        rig.Compose("に");
        rig.Insert("日", TextInsertKind.Composed);
        rig.Tap(KeyCode.KeyZ, KeyModifiers.Control);
        Assert.That(rig.Field.Shown, Is.EqualTo("ab cdPASTE"));
        rig.Tap(KeyCode.KeyZ, KeyModifiers.Control);
        Assert.That(rig.Field.Shown, Is.EqualTo("ab cd"));
        rig.Tap(KeyCode.KeyZ, KeyModifiers.Control);
        Assert.That(rig.Field.Shown, Is.EqualTo("ab"), "a space starts a new group");
        rig.Tap(KeyCode.KeyZ, KeyModifiers.Control | KeyModifiers.Shift);
        Assert.That(rig.Field.Shown, Is.EqualTo("ab cd"));
        rig.Tap(KeyCode.Enter);
        rig.Click();
        rig.Tap(KeyCode.KeyZ, KeyModifiers.Control);
        Assert.That(rig.Field.Shown, Is.EqualTo("ab cd"), "nothing to undo in a new session");
    }

    [Test]
    public void CopyAndCut_WriteTheSelection_AndPasteAsksTheClipboard()
    {
        using UiFieldRig rig = new UiFieldRig();
        UiClipboardFake clipboard = new UiClipboardFake();
        rig.Input.Clipboard = clipboard;
        rig.Click();
        rig.Type("hello");
        rig.Tap(KeyCode.ArrowLeft, KeyModifiers.Shift);
        rig.Tap(KeyCode.ArrowLeft, KeyModifiers.Shift);
        rig.Tap(KeyCode.KeyC, KeyModifiers.Control);
        rig.Tap(KeyCode.KeyX, KeyModifiers.Control);
        rig.Tap(KeyCode.KeyV, KeyModifiers.Control);
        Assert.That(clipboard.Written, Is.EqualTo(new[] { "lo", "lo" }));
        Assert.That(rig.Field.Shown, Is.EqualTo("hel"));
        Assert.That(clipboard.PasteRequests, Is.EqualTo(1));
        rig.Insert("p", TextInsertKind.Pasted);
        Assert.That(rig.Field.Shown, Is.EqualTo("help"));
    }

    [Test]
    public void TheTextInputsCaret_IsInSurfacePixels_PastTheRootsOrigin()
    {
        using UiFieldRig rig = new UiFieldRig();
        rig.Rig.Root.Origin = new Vector2I(300, 200);
        rig.Rig.Layout();
        rig.Click(440, 210);
        TextInputState input = rig.Input.TextInputOf(rig.User)!.Value;
        Assert.That(input.Caret.Min.X, Is.GreaterThanOrEqualTo(300).And.LessThan(450));
        Assert.That(input.Caret.Min.Y, Is.GreaterThanOrEqualTo(200).And.LessThan(230));
    }

    [Test]
    public void OnlyAUserWithATextSourceEdits_AndOneUserAtATime()
    {
        using UiFieldRig rig = new UiFieldRig(navigation: true);
        UiUser second = rig.Input.AddUser();
        rig.Input.Update(0);
        rig.Input.Navigate(second, NavAction.Accept, NavPhase.Pressed, false);
        rig.Input.Navigate(second, NavAction.Accept, NavPhase.Released, false);
        Assert.That(second.Editing, Is.Null, "a gamepad user has no text source yet");
        rig.Click();
        second.TypesText = true;
        Assert.Throws<InvalidOperationException>(() => second.BeginEditing(rig.Node));
    }

    [Test]
    public void TheTextInput_ShowsTheSessionsTextSelectionAndCaret()
    {
        using UiFieldRig rig = new UiFieldRig();
        Assert.That(rig.Input.TextInputOf(rig.User), Is.Null);
        rig.Click();
        rig.Type("abc");
        rig.Tap(KeyCode.ArrowLeft, KeyModifiers.Shift);
        TextInputState input = rig.Input.TextInputOf(rig.User)!.Value;
        Assert.That((input.Value, input.SelectionStart, input.SelectionEnd), Is.EqualTo(("abc", 2, 3)));
        Assert.That(input.Caret.Min.X, Is.GreaterThan(0).And.LessThan(150));
        Assert.That(input.Caret.Max.Y, Is.GreaterThan(input.Caret.Min.Y));
        List<ulong?> updated = new List<ulong?>();
        rig.Input.Updated += input => updated.Add(input.TextInputOf(rig.User)?.Session);
        rig.Input.Update(1);
        Assert.That(updated, Is.EqualTo(new ulong?[] { input.Session }));
    }

    [Test]
    public void ArrowsHomeEndAndBackspace_EditByCluster()
    {
        using UiFieldRig rig = new UiFieldRig();
        rig.Click();
        rig.Insert("ab👍🏽c", TextInsertKind.Typed);
        rig.Tap(KeyCode.ArrowLeft);
        rig.Tap(KeyCode.Backspace);
        Assert.That(rig.Field.Shown, Is.EqualTo("abc"), "Backspace takes the whole emoji");
        rig.Tap(KeyCode.Home);
        rig.Tap(KeyCode.Delete);
        Assert.That(rig.Field.Shown, Is.EqualTo("bc"));
        rig.Tap(KeyCode.End);
        rig.Insert("d", TextInsertKind.Typed);
        Assert.That(rig.Field.Shown, Is.EqualTo("bcd"));
        rig.Tap(KeyCode.KeyA, KeyModifiers.Control);
        rig.Insert("z", TextInsertKind.Typed);
        Assert.That(rig.Field.Shown, Is.EqualTo("z"), "typing replaces the selection");
    }

    [Test]
    public void AltGr_Types_AndNeverFiresAShortcut()
    {
        using UiFieldRig rig = new UiFieldRig();
        rig.Click();
        rig.Insert("abc", TextInsertKind.Typed);
        // Polish AltGr+A types ą: Control and Alt together, which isn't a command.
        rig.KeyDown(KeyCode.KeyA, 'a', KeyModifiers.Control | KeyModifiers.Alt);
        rig.Insert("ą", TextInsertKind.Typed);
        rig.KeyUp(KeyCode.KeyA, 'a');
        Assert.That(rig.Field.Shown, Is.EqualTo("abcą"), "nothing selected all first");
    }

    [Test]
    public void CompositionArrivingAfterEditingEnded_IsDropped_NeverTheGames()
    {
        using UiFieldRig rig = new UiFieldRig();
        rig.Click();
        ulong session = rig.Session;
        rig.Compose("한");
        rig.User.EndEditing(commit: true);
        Assert.That(rig.Field.Text.Value, Is.EqualTo("한"));
        // The platform's own end of that composition, in flight as editing ended.
        Assert.That(rig.Input.TextPreedit(rig.User, new TextPreeditEventData("", false, 0, 0, session)), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Input.TextInsert(rig.User, new TextInsertEventData("한", TextInsertKind.Composed, session)), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Input.TextInsert(rig.User, new TextInsertEventData("한", TextInsertKind.Composed, 0)), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Insert("x", TextInsertKind.Typed), Is.EqualTo(InputResult.Unused), "typing with nothing editing is still the game's");
    }

    [Test]
    public void SetText_NeverLeavesTheCaretInsideASurrogatePair()
    {
        using UiFieldRig rig = new UiFieldRig();
        rig.Click();
        rig.Insert("abc", TextInsertKind.Typed);
        rig.Field.SetText("ab\U0001F44D", TextCaretPolicy.KeepClamped);
        Assert.That(rig.Field.Selection, Is.EqualTo((2, 2)));
        rig.Insert("x", TextInsertKind.Typed);
        Assert.That(rig.Field.Shown, Is.EqualTo("abx\U0001F44D"));
    }

    [Test]
    public void AFieldBeneathAMenuHoldingFocus_DoesntEdit()
    {
        using UiFieldRig rig = new UiFieldRig();
        Layer menu = rig.Rig.Root.AddLayer("menu");
        menu.Navigation = true;
        menu.Root.Layout = new UiPlaceLayout();
        Node item = rig.Rig.Root.CreateNode();
        item.Layout = new UiPlaceLayout();
        item.LayoutParams = new UiPlaceParams(UiTest.R(0, 100, 40, 20));
        item.Focusable = Focusable.Navigation;
        menu.Root.Add(item);
        rig.Rig.Layout();
        rig.Input.Update(1);
        rig.Click();
        Assert.That(rig.User.Editing, Is.Null);
        Assert.That(rig.User.Focused, Is.SameAs(item));
        Assert.Throws<InvalidOperationException>(() => rig.User.BeginEditing(rig.Node));
    }
}
