using System;
using System.Collections.Generic;
using Buckminster.Input;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

// Keys and navigation through UiInputRig: a key goes down, repeats and comes up for the primary user.
internal static class UiFocusRig
{
    public static InputResult Down(this UiInputRig rig, KeyCode code, KeyModifiers modifiers = KeyModifiers.None, UiUser? user = null)
    {
        return rig.Input.Key(user ?? rig.Input.PrimaryUser, new KeyEventData(code, default, pressed: true, repeat: false, cancelled: false, modifiers));
    }

    public static InputResult Repeat(this UiInputRig rig, KeyCode code, UiUser? user = null)
    {
        return rig.Input.Key(user ?? rig.Input.PrimaryUser, new KeyEventData(code, default, pressed: true, repeat: true, cancelled: false, KeyModifiers.None));
    }

    public static InputResult Up(this UiInputRig rig, KeyCode code, bool cancelled = false, UiUser? user = null)
    {
        return rig.Input.Key(user ?? rig.Input.PrimaryUser, new KeyEventData(code, default, pressed: false, repeat: false, cancelled, KeyModifiers.None));
    }

    public static InputResult Tap(this UiInputRig rig, KeyCode code, KeyModifiers modifiers = KeyModifiers.None)
    {
        rig.Down(code, modifiers);
        return rig.Up(code);
    }

    // A focusable button: logs Accept presses and activations, as "name accept" on a release that isn't cancelled.
    public static UiNode Button(this UiInputRig rig, UiNode parent, string name, float x, float y, float width = 40, float height = 20, Focusable focusable = Focusable.Navigation)
    {
        UiNode button = rig.Box(parent, x, y, width, height);
        button.Focusable = focusable;
        button.Behaviors.Add(new InputSlots
        {
            Navigating = nav =>
            {
                if (nav.Action != NavAction.Accept)
                {
                    return;
                }
                nav.Use();
                if (nav.Phase == NavPhase.Released && !nav.Cancelled)
                {
                    rig.Log.Add($"{name} accept");
                }
                else if (nav.Phase == NavPhase.Repeat)
                {
                    rig.Log.Add($"{name} repeat");
                }
            },
        });
        return button;
    }
}

[TestFixture]
public class UiFocusTests : UiInputFixture
{
    private static UiInputRig Menu()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        return rig;
    }

    [Test]
    public void ANavigationLayer_HoldsFocus_OnItsFirstFocusable()
    {
        UiInputRig rig = Menu();
        UiNode a = rig.Button(rig.Page, "a", 0, 0);
        rig.Button(rig.Page, "b", 0, 30);
        rig.Layout();
        rig.Input.Update(0);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(a));
        Assert.That(a.IsFocused(rig.Input.PrimaryUser), Is.True);
        Assert.That(rig.Page.IsFocusWithin(rig.Input.PrimaryUser), Is.True);
    }

    [Test]
    public void AHudLayer_LeavesKeysToTheGame()
    {
        UiInputRig rig = new UiInputRig();
        rig.Button(rig.Page, "a", 0, 0);
        rig.Layout();
        rig.Input.Update(0);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.Null);
        Assert.That(rig.Down(KeyCode.Space), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Up(KeyCode.Space), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Down(KeyCode.ArrowDown), Is.EqualTo(InputResult.Unused));
    }

    [Test]
    public void APressFocusesOnlyPressFocusableNodes_AndTheGamesPressTakesItBack()
    {
        UiInputRig rig = new UiInputRig();
        UiNode button = rig.Button(rig.Page, "button", 0, 0);
        UiNode field = rig.Box(rig.Page, 0, 50, 100, 20);
        field.Focusable = Focusable.NavigationAndPress;
        field.Behaviors.Add(new InputSlots { Keying = key => key.Use() });
        rig.Layout();
        rig.Press(10, 10);
        rig.Release(10, 10);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.Null, "clicking a button never takes the keyboard");
        rig.Press(10, 55);
        rig.Release(10, 55);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(field));
        Assert.That(rig.Down(KeyCode.KeyW), Is.EqualTo(InputResult.Used), "a field a press focused takes keys, even in a HUD");
        rig.Up(KeyCode.KeyW);
        rig.Press(150, 150);
        rig.Release(150, 150);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.Null);
        Assert.That(rig.Down(KeyCode.KeyW), Is.EqualTo(InputResult.Unused));
        Assert.That(button.IsFocused(rig.Input.PrimaryUser), Is.False);
    }

    [Test]
    public void FocusIsPerUser()
    {
        UiInputRig rig = Menu();
        UiNode a = rig.Button(rig.Page, "a", 0, 0);
        UiNode b = rig.Button(rig.Page, "b", 0, 30);
        UiUser second = rig.Input.AddUser();
        rig.Layout();
        rig.Input.Update(0);
        second.Focus(b);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(a));
        Assert.That(second.Focused, Is.SameAs(b));
        rig.Tap(KeyCode.Enter);
        rig.Down(KeyCode.Enter, user: second);
        rig.Up(KeyCode.Enter, user: second);
        Assert.That(rig.Log, Is.EqualTo(new[] { "a accept", "b accept" }));
    }

    [Test]
    public void TheInvariant_RestoresRememberedThenDefaultThenFirst()
    {
        UiInputRig rig = Menu();
        UiNode a = rig.Button(rig.Page, "a", 0, 0);
        UiNode b = rig.Button(rig.Page, "b", 0, 30);
        UiNode c = rig.Button(rig.Page, "c", 0, 60);
        rig.Layout();
        rig.Input.Update(0);
        rig.Input.PrimaryUser.Focus(b);
        // A dialog over the menu takes focus; closing it brings back the menu's remembered node.
        Layer dialogs = rig.Root.AddLayer("dialogs");
        dialogs.Navigation = true;
        dialogs.Root.Layout = new UiPlaceLayout();
        UiNode ok = rig.Button(dialogs.Root, "ok", 100, 100);
        rig.Layout();
        rig.Input.Update(1);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(ok));
        dialogs.Root.Remove(ok);
        rig.Layout();
        rig.Input.Update(2);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(b));
        // The focused node leaving: the default, then the first.
        rig.Page.DefaultFocus = c;
        rig.Page.Remove(b);
        rig.Layout();
        rig.Input.Update(3);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(c));
        c.Enabled = false;
        rig.Input.Update(4);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(a));
    }

    [Test]
    public void FocusCallbacks_ArriveAfterTheStep_LostThenGained()
    {
        UiInputRig rig = Menu();
        UiNode a = rig.Button(rig.Page, "a", 0, 0);
        UiNode b = rig.Button(rig.Page, "b", 0, 30);
        a.Behaviors.Add(new InputSlots { FocusChanging = change => rig.Log.Add($"a {(change.Gained ? "gained" : "lost")}") });
        b.Behaviors.Add(new InputSlots { FocusChanging = change => rig.Log.Add($"b {(change.Gained ? "gained" : "lost")}") });
        rig.Layout();
        rig.Input.Update(0);
        rig.Tap(KeyCode.ArrowDown);
        Assert.That(rig.Log, Is.EqualTo(new[] { "a gained", "a lost", "b gained" }));
    }

    [Test]
    public void ProgrammaticFocus_RefusesWhatCantHoldIt()
    {
        UiInputRig rig = Menu();
        UiNode plain = rig.Box(rig.Page, 0, 0, 10, 10);
        rig.Layout();
        Assert.Throws<ArgumentException>(() => rig.Input.PrimaryUser.Focus(plain));
    }
}

[TestFixture]
public class UiKeyTests : UiInputFixture
{
    private static UiInputRig Menu()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        return rig;
    }

    [Test]
    public void AFocusedBehaviour_BeatsTheBindings()
    {
        UiInputRig rig = Menu();
        UiNode field = rig.Button(rig.Page, "field", 0, 0);
        rig.Button(rig.Page, "below", 0, 30);
        field.Behaviors.Add(new InputSlots { Keying = key => key.Use() });
        rig.Layout();
        Assert.That(rig.Tap(KeyCode.ArrowDown), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(field));
    }

    [Test]
    public void Accept_ActivatesOnRelease_NeverOnRepeatOrACancelledRelease()
    {
        UiInputRig rig = Menu();
        rig.Button(rig.Page, "a", 0, 0);
        rig.Layout();
        rig.Down(KeyCode.Enter);
        Assert.That(rig.Log, Is.Empty);
        rig.Repeat(KeyCode.Enter);
        rig.Up(KeyCode.Enter);
        rig.Down(KeyCode.Space);
        rig.Up(KeyCode.Space, cancelled: true);
        rig.Input.Navigate(rig.Input.PrimaryUser, NavAction.Accept, NavPhase.Pressed, false);
        rig.Input.Navigate(rig.Input.PrimaryUser, NavAction.Accept, NavPhase.Released, false);
        Assert.That(rig.Log, Is.EqualTo(new[] { "a repeat", "a accept", "a accept" }));
    }

    [Test]
    public void IsKeyTaken_FollowsWhoTookThePress_UntilItsRelease()
    {
        UiInputRig rig = Menu();
        rig.Layout();
        UiUser user = rig.Input.PrimaryUser;
        // Nothing to move focus to: a direction no one used is the game's, as any other key is.
        Assert.That(rig.Down(KeyCode.ArrowDown), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Input.IsKeyTaken(user, KeyCode.ArrowDown), Is.False);
        rig.Up(KeyCode.ArrowDown);
        rig.Button(rig.Page, "a", 0, 0);
        rig.Layout();
        Assert.That(rig.Down(KeyCode.ArrowDown), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Input.IsKeyTaken(user, KeyCode.ArrowDown), Is.True);
        Assert.That(rig.Input.IsKeyTaken(user, KeyCode.KeyW), Is.False, "a key not held");
        rig.Up(KeyCode.ArrowDown, cancelled: true);
        Assert.That(rig.Input.IsKeyTaken(user, KeyCode.ArrowDown), Is.False);
        UiNode dialog = rig.Button(rig.Page, "dialog", 50, 50);
        dialog.Modal = true;
        rig.Layout();
        Assert.That(rig.Down(KeyCode.KeyW), Is.EqualTo(InputResult.Blocked));
        Assert.That(rig.Input.IsKeyTaken(user, KeyCode.KeyW), Is.True, "a modal blocked it");
        rig.Up(KeyCode.KeyW);
        Assert.That(rig.Input.IsKeyTaken(user, KeyCode.KeyW), Is.False);
    }

    [Test]
    public void AKeyTheGameOwns_StaysTheGamesWhenAModalOpens()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layout();
        Assert.That(rig.Down(KeyCode.KeyW), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Down(KeyCode.Escape), Is.EqualTo(InputResult.Unused));
        UiNode dialog = rig.Button(rig.Page, "dialog", 50, 50);
        dialog.Modal = true;
        rig.Layout();
        Assert.That(rig.Repeat(KeyCode.Escape), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Up(KeyCode.Escape), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Up(KeyCode.KeyW), Is.EqualTo(InputResult.Unused));
        // A fresh press now meets the modal.
        Assert.That(rig.Down(KeyCode.KeyW), Is.EqualTo(InputResult.Blocked));
        Assert.That(rig.Up(KeyCode.KeyW), Is.EqualTo(InputResult.Blocked));
    }

    [Test]
    public void AKeyTheUiOwns_StaysTheUisAfterItsOwnerCloses()
    {
        UiInputRig rig = Menu();
        UiNode close = rig.Box(rig.Page, 0, 0, 40, 20);
        close.Focusable = Focusable.Navigation;
        close.Behaviors.Add(new InputSlots
        {
            Navigating = nav =>
            {
                nav.Use();
                if (nav.Action == NavAction.Back && nav.Phase == NavPhase.Pressed)
                {
                    rig.Page.Remove(close);
                }
            },
        });
        rig.Layout();
        Assert.That(rig.Down(KeyCode.Escape), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Repeat(KeyCode.Escape), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Up(KeyCode.Escape), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Down(KeyCode.Escape), Is.EqualTo(InputResult.Unused));
    }
}

[TestFixture]
public class UiNavigationTests : UiInputFixture
{
    private static UiInputRig Menu()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        return rig;
    }

    [Test]
    public void Directions_FindTheNearestInTheBand_KeepingTheColumn()
    {
        UiInputRig rig = Menu();
        // A ragged grid: a wide row between two narrow ones; going down and down again keeps the right-hand column.
        UiNode topLeft = rig.Button(rig.Page, "tl", 0, 0);
        UiNode topRight = rig.Button(rig.Page, "tr", 100, 0);
        UiNode wide = rig.Button(rig.Page, "wide", 0, 30, 140);
        UiNode bottomLeft = rig.Button(rig.Page, "bl", 0, 60);
        UiNode bottomRight = rig.Button(rig.Page, "br", 100, 60);
        rig.Layout();
        rig.Input.PrimaryUser.Focus(topRight);
        rig.Tap(KeyCode.ArrowDown);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(wide));
        rig.Tap(KeyCode.ArrowDown);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(bottomRight));
        rig.Tap(KeyCode.ArrowLeft);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(bottomLeft));
        rig.Tap(KeyCode.ArrowUp);
        rig.Tap(KeyCode.ArrowUp);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(topLeft));
    }

    [Test]
    public void AnExplicitNeighbour_BeatsTheSearch_AndBlockStops()
    {
        UiInputRig rig = Menu();
        UiNode a = rig.Button(rig.Page, "a", 0, 0);
        rig.Button(rig.Page, "b", 0, 30);
        UiNode far = rig.Button(rig.Page, "far", 150, 150);
        a.SetNeighbor(NavAction.Down, NavNeighbor.To(far));
        a.SetNeighbor(NavAction.Right, NavNeighbor.Block);
        rig.Layout();
        rig.Input.Update(0);
        rig.Tap(KeyCode.ArrowRight);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(a));
        rig.Tap(KeyCode.ArrowDown);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(far));
    }

    [Test]
    public void EdgeRules_StopWrapAndExit()
    {
        UiInputRig rig = Menu();
        UiNode outsideAbove = rig.Button(rig.Page, "above", 0, 0);
        UiNode list = rig.Box(rig.Page, 0, 30, 100, 100, HitMode.Children);
        list.FocusScope = true;
        UiNode first = rig.Button(list, "first", 0, 0);
        UiNode last = rig.Button(list, "last", 0, 30);
        rig.Layout();
        List<string> failed = new List<string>();
        list.Behaviors.Add(new InputSlots { NavigationFailing = failure => failed.Add(failure.Action.ToString()) });
        rig.Input.PrimaryUser.Focus(last);
        rig.Tap(KeyCode.ArrowDown);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(last));
        Assert.That(failed, Is.EqualTo(new[] { "Down" }));
        list.NavEdge = NavEdge.Wrap;
        rig.Tap(KeyCode.ArrowDown);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(first));
        rig.Tap(KeyCode.Tab, KeyModifiers.Shift);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(last));
        list.NavEdge = NavEdge.Exit;
        rig.Input.PrimaryUser.Focus(first);
        rig.Tap(KeyCode.ArrowUp);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(outsideAbove));
    }

    [Test]
    public void Tab_FollowsTreeOrder()
    {
        UiInputRig rig = Menu();
        UiNode a = rig.Button(rig.Page, "a", 100, 0);
        UiNode b = rig.Button(rig.Page, "b", 0, 0);
        rig.Layout();
        rig.Input.Update(0);
        rig.Tap(KeyCode.Tab);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(b));
        Assert.That(a.IsFocused(rig.Input.PrimaryUser), Is.False);
    }

    [Test]
    public void MovingFocus_RevealsItInAScroll()
    {
        UiInputRig rig = Menu();
        UiNode viewport = rig.Box(rig.Page, 0, 0, 100, 100, HitMode.Children);
        LayoutScroll scroll = new LayoutScroll();
        viewport.Layout = scroll;
        UiNode content = new UiNode();
        content.Layout = new UiPlaceLayout();
        content.Height = SizeSpec.Fixed(400);
        viewport.Add(content);
        for (int row = 0; row < 10; row++)
        {
            rig.Button(content, $"row{row}", 0, row * 40, 100, 30);
        }
        rig.Layout();
        rig.Input.Update(0);
        for (int step = 0; step < 4; step++)
        {
            rig.Tap(KeyCode.ArrowDown);
            rig.Layout();
        }
        // Row 4 spans 160 to 190: the viewport scrolls so its bottom is in view.
        Assert.That(scroll.Offset.Value, Is.EqualTo(90));
    }

    [Test]
    public void EveryFocusableInAScope_IsReachable()
    {
        UiInputRig rig = Menu();
        List<UiNode> buttons = new List<UiNode>();
        // An irregular layout: staggered rows of different widths.
        float[] widths = { 30, 60, 20, 45, 35 };
        for (int row = 0; row < 4; row++)
        {
            float x = row * 7;
            for (int col = 0; col < 5; col++)
            {
                float width = widths[(row + col) % widths.Length];
                buttons.Add(rig.Button(rig.Page, $"r{row}c{col}", x, row * 30, width, 20));
                x += width + 5;
            }
        }
        rig.Layout();
        rig.Input.Update(0);
        // A walk over every direction from every node reached: each focusable must turn up.
        HashSet<UiNode> reached = new HashSet<UiNode> { rig.Input.PrimaryUser.Focused! };
        Queue<UiNode> frontier = new Queue<UiNode>(reached);
        KeyCode[] keys = { KeyCode.ArrowUp, KeyCode.ArrowDown, KeyCode.ArrowLeft, KeyCode.ArrowRight };
        while (frontier.Count > 0)
        {
            UiNode from = frontier.Dequeue();
            foreach (KeyCode key in keys)
            {
                rig.Input.PrimaryUser.Focus(from);
                rig.Tap(key);
                UiNode to = rig.Input.PrimaryUser.Focused!;
                if (reached.Add(to))
                {
                    frontier.Enqueue(to);
                }
            }
        }
        Assert.That(reached, Is.EquivalentTo(buttons));
    }
}

[TestFixture]
public class UiFocusVisibleTests : UiInputFixture
{
    [Test]
    public void FocusShows_ForKeys_AndHides_ForARealPointer()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        rig.Button(rig.Page, "a", 0, 0);
        rig.Button(rig.Page, "b", 0, 30);
        rig.Layout();
        rig.Input.Update(0);
        UiUser user = rig.Input.PrimaryUser;
        Assert.That(user.FocusVisible, Is.False);
        rig.Tap(KeyCode.ArrowDown);
        Assert.That(user.FocusVisible, Is.True);
        // Re-hit-testing at Update isn't the user moving the pointer.
        rig.Input.Update(1);
        rig.Move(150, 150);
        rig.Move(152, 152);
        Assert.That(user.FocusVisible, Is.True, "a twitch doesn't hide it");
        rig.Move(170, 170);
        Assert.That(user.FocusVisible, Is.False);
        rig.Tap(KeyCode.ArrowUp);
        Assert.That(user.FocusVisible, Is.True);
        rig.Press(150, 150);
        Assert.That(user.FocusVisible, Is.False);
    }
}

// The cases the second review found: coming back to the right place, focus asked for mid-step, search quality, reveal between layouts, duplicate presses.
[TestFixture]
public class UiFocusEdgeTests : UiInputFixture
{
    private static UiInputRig Menu()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        return rig;
    }

    [Test]
    public void ClosingAPopup_ReturnsFocusToItsOpener()
    {
        UiInputRig rig = Menu();
        rig.Button(rig.Page, "a", 0, 0);
        UiNode opener = rig.Button(rig.Page, "opener", 0, 30);
        rig.Layout();
        rig.Input.PrimaryUser.Focus(opener);
        UiNode list = new UiNode();
        list.Layout = new UiPlaceLayout();
        list.Width = SizeSpec.Fixed(60);
        list.Height = SizeSpec.Fixed(60);
        list.Modal = true;
        UiNode item = rig.Button(list, "item", 0, 0);
        Popup popup = rig.Layer.Open(list, opener, new Placement(opener, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        rig.Layout();
        rig.Input.Update(0);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(item));
        rig.Layer.Close(popup);
        rig.Layout();
        rig.Input.Update(1);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(opener));
    }

    [Test]
    public void LosingTheFocusedNode_StaysInItsOwnScope()
    {
        UiInputRig rig = Menu();
        rig.Button(rig.Page, "header", 0, 0);
        UiNode list = rig.Box(rig.Page, 0, 30, 100, 150, HitMode.Children);
        list.FocusScope = true;
        UiNode first = rig.Button(list, "first", 0, 0);
        UiNode second = rig.Button(list, "second", 0, 30);
        UiNode third = rig.Button(list, "third", 0, 60);
        list.DefaultFocus = second;
        rig.Layout();
        rig.Input.PrimaryUser.Focus(third);
        third.Enabled = false;
        rig.Input.Update(0);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(second), "the list's default, not the layer's first");
        Assert.That(first.IsFocused(rig.Input.PrimaryUser), Is.False);
    }

    [Test]
    public void EnteringANestedScope_GoesToItsRememberedOrDefault()
    {
        UiInputRig rig = Menu();
        UiNode left = rig.Button(rig.Page, "left", 0, 50);
        UiNode grid = rig.Box(rig.Page, 100, 0, 100, 150, HitMode.Children);
        grid.FocusScope = true;
        rig.Button(grid, "g1", 0, 50);
        UiNode g2 = rig.Button(grid, "g2", 0, 100);
        UiNode g0 = rig.Button(grid, "g0", 50, 0);
        grid.DefaultFocus = g2;
        rig.Layout();
        rig.Input.PrimaryUser.Focus(left);
        rig.Tap(KeyCode.ArrowRight);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(g2));
        rig.Input.PrimaryUser.Focus(g0);
        rig.Input.PrimaryUser.Focus(left);
        rig.Tap(KeyCode.ArrowRight);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(g0), "what it last held beats its default");
    }

    [Test]
    public void FocusingANodeMadeInTheSameHandler_Works()
    {
        UiInputRig rig = Menu();
        UiNode opener = rig.Box(rig.Page, 0, 0, 40, 20);
        opener.Focusable = Focusable.Navigation;
        UiNode? made = null;
        opener.Behaviors.Add(new InputSlots
        {
            Navigating = nav =>
            {
                if (nav.Action != NavAction.Accept)
                {
                    return;
                }
                nav.Use();
                if (nav.Phase == NavPhase.Released)
                {
                    made = rig.Button(rig.Page, "made", 0, 100);
                    rig.Input.PrimaryUser.Focus(made);
                }
            },
        });
        rig.Layout();
        rig.Tap(KeyCode.Enter);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(made));
    }

    [Test]
    public void FocusAskedForInACallback_AppliesBeforeTheNextKey()
    {
        UiInputRig rig = Menu();
        UiNode a = rig.Button(rig.Page, "a", 0, 0);
        UiNode elsewhere = rig.Button(rig.Page, "elsewhere", 150, 150);
        rig.Page.Behaviors.Add(new InputSlots { NavigationFailing = failure => rig.Input.PrimaryUser.Focus(elsewhere) });
        rig.Layout();
        rig.Input.PrimaryUser.Focus(a);
        rig.Tap(KeyCode.ArrowUp);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(elsewhere));
    }

    [Test]
    public void FocusUnderANavigationLayerThatHoldsIt_IsReportedNotTaken()
    {
        Scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("was dropped"));
        UiInputRig rig = Menu();
        UiNode low = rig.Button(rig.Page, "low", 0, 0);
        Layer dialogs = rig.Root.AddLayer("dialogs");
        dialogs.Navigation = true;
        dialogs.Root.Layout = new UiPlaceLayout();
        UiNode ok = rig.Button(dialogs.Root, "ok", 100, 100);
        rig.Layout();
        rig.Input.Update(0);
        bool asked = false;
        ok.Behaviors.Add(new InputSlots
        {
            FocusChanging = change =>
            {
                if (!asked)
                {
                    asked = true;
                    rig.Input.PrimaryUser.Focus(low);
                }
            },
        });
        rig.Input.PrimaryUser.Focus(null);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(ok));
    }

    [Test]
    public void ANearRowItMisses_BeatsAFarOneInItsBand()
    {
        UiInputRig rig = Menu();
        UiNode from = rig.Button(rig.Page, "from", 50, 0, 20, 20);
        UiNode near = rig.Button(rig.Page, "near", 0, 30, 45, 20);
        rig.Button(rig.Page, "near2", 75, 30, 45, 20);
        rig.Button(rig.Page, "far", 0, 180, 120, 20);
        rig.Layout();
        rig.Input.PrimaryUser.Focus(from);
        rig.Tap(KeyCode.ArrowDown);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(near));
    }

    [Test]
    public void ANeighbourJumpOrTab_StartsAFreshColumn()
    {
        UiInputRig rig = Menu();
        UiNode l1 = rig.Button(rig.Page, "l1", 0, 0);
        UiNode r1 = rig.Button(rig.Page, "r1", 100, 0);
        rig.Button(rig.Page, "l2", 0, 30);
        UiNode r2 = rig.Button(rig.Page, "r2", 100, 30);
        l1.SetNeighbor(NavAction.Down, NavNeighbor.To(r2));
        rig.Layout();
        rig.Input.PrimaryUser.Focus(l1);
        rig.Tap(KeyCode.ArrowDown);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(r2));
        rig.Tap(KeyCode.ArrowUp);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(r1));
    }

    [Test]
    public void RevealBetweenLayouts_ScrollsOnlyAsFarAsNeeded()
    {
        UiInputRig rig = Menu();
        UiNode viewport = rig.Box(rig.Page, 0, 0, 100, 100, HitMode.Children);
        LayoutScroll scroll = new LayoutScroll();
        viewport.Layout = scroll;
        UiNode content = new UiNode();
        content.Layout = new UiPlaceLayout();
        content.Height = SizeSpec.Fixed(400);
        viewport.Add(content);
        for (int row = 0; row < 10; row++)
        {
            rig.Button(content, $"row{row}", 0, row * 40, 100, 30);
        }
        rig.Layout();
        rig.Input.Update(0);
        // Four moves in one frame: row 4 (160 to 190) ends at the viewport's bottom, as with a layout after each.
        for (int step = 0; step < 4; step++)
        {
            rig.Tap(KeyCode.ArrowDown);
        }
        Assert.That(scroll.Offset.Value, Is.EqualTo(90));
        rig.Layout();
        for (int step = 0; step < 4; step++)
        {
            rig.Tap(KeyCode.ArrowUp);
        }
        Assert.That(scroll.Offset.Value, Is.EqualTo(0));
    }

    [Test]
    public void ADuplicatePress_IsARepeatOfTheFirst()
    {
        UiInputRig rig = Menu();
        rig.Button(rig.Page, "a", 0, 0);
        rig.Layout();
        rig.Down(KeyCode.Enter);
        rig.Down(KeyCode.Enter);
        rig.Up(KeyCode.Enter);
        Assert.That(rig.Log, Is.EqualTo(new[] { "a repeat", "a accept" }));
    }

    [Test]
    public void Back_ReachesADialogWithNothingFocusable()
    {
        UiInputRig rig = Menu();
        rig.Page.Behaviors.Add(new InputSlots
        {
            Navigating = nav =>
            {
                if (nav.Action == NavAction.Back)
                {
                    nav.Use();
                    rig.Log.Add($"back {nav.Phase}");
                }
            },
        });
        rig.Layout();
        Assert.That(rig.Tap(KeyCode.Escape), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Log, Is.EqualTo(new[] { "back Pressed", "back Released" }));
    }

    [Test]
    public void AFocusChange_SaysWhatMovedFocus()
    {
        UiInputRig rig = Menu();
        UiNode a = rig.Button(rig.Page, "a", 0, 0);
        UiNode b = rig.Button(rig.Page, "b", 0, 30);
        List<string> causes = new List<string>();
        b.Behaviors.Add(new InputSlots { FocusChanging = change => causes.Add($"{(change.Gained ? "gained" : "lost")} {change.Cause}") });
        rig.Layout();
        rig.Input.Update(0);
        rig.Tap(KeyCode.ArrowDown);
        rig.Tap(KeyCode.ArrowUp);
        rig.Tap(KeyCode.Tab);
        rig.Input.PrimaryUser.Focus(a);
        Assert.That(causes, Is.EqualTo(new[] { "gained Directional", "lost Directional", "gained Sequential", "lost Code" }));
    }
}

// A held Accept presses the node whose behaviour took it (UiNode.IsPressed), as a pointer press does.
[TestFixture]
public class UiHeldAcceptTests : UiInputFixture
{
    // Takes Accept and tracks pointer presses, as a button does.
    private static InputSlots TakesAccept()
    {
        return new InputSlots
        {
            Pressed = press => press.Track(),
            Navigating = nav =>
            {
                if (nav.Action == NavAction.Accept)
                {
                    nav.Use();
                }
            },
        };
    }

    [Test]
    public void HeldAccept_PressesTheNodeThatTookIt_UntilReleasedOrItCantHearIt()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        UiNode button = rig.Box(rig.Page, 0, 0, 50, 50);
        button.Focusable = Focusable.Navigation;
        button.Behaviors.Add(TakesAccept());
        rig.Layout();
        rig.Input.Update(0);
        rig.Down(KeyCode.Enter);
        Assert.That(button.IsPressed, Is.True);
        rig.Up(KeyCode.Enter);
        Assert.That(button.IsPressed, Is.False);
        rig.Input.Navigate(rig.Input.PrimaryUser, NavAction.Accept, NavPhase.Pressed, false);
        Assert.That(button.IsPressed, Is.True);
        rig.Input.Navigate(rig.Input.PrimaryUser, NavAction.Accept, NavPhase.Released, true);
        Assert.That(button.IsPressed, Is.False, "a cancelled release ends it too");
        rig.Down(KeyCode.Enter);
        button.Enabled = false;
        rig.Input.Update(0);
        Assert.That(button.IsPressed, Is.False, "a node that can't hear Accept isn't pressed by it");
        button.Enabled = true;
        rig.Input.Update(0);
        Assert.That(button.IsPressed, Is.True, "the press is still held, and the node can hear it again");
        rig.Up(KeyCode.Enter);
    }

    [Test]
    public void HeldAccept_AndAPointer_PressTogether()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        UiNode button = rig.Box(rig.Page, 0, 0, 50, 50);
        button.Focusable = Focusable.Navigation;
        button.Behaviors.Add(TakesAccept());
        rig.Layout();
        rig.Input.Update(0);
        rig.Down(KeyCode.Enter);
        rig.Press(10, 10);
        rig.Up(KeyCode.Enter);
        Assert.That(button.IsPressed, Is.True, "the pointer still holds it");
        rig.Release(10, 10);
        Assert.That(button.IsPressed, Is.False);
    }

    [Test]
    public void AnAncestorThatTookAccept_IsPressed_NotTheFocusedNode()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        UiNode outer = rig.Box(rig.Page, 0, 0, 100, 100);
        outer.Behaviors.Add(TakesAccept());
        UiNode inner = rig.Box(outer, 0, 0, 50, 50);
        inner.Focusable = Focusable.Navigation;
        rig.Layout();
        rig.Input.Update(0);
        rig.Down(KeyCode.Enter);
        Assert.That((outer.IsPressed, inner.IsPressed), Is.EqualTo((true, false)));
        rig.Up(KeyCode.Enter);
    }

    [Test]
    public void HeldAccept_EndsWhenItsNodeLeavesTheTree()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        UiNode outer = rig.Box(rig.Page, 0, 0, 100, 100);
        outer.Behaviors.Add(TakesAccept());
        UiNode inner = rig.Box(outer, 0, 0, 50, 50);
        inner.Focusable = Focusable.Navigation;
        rig.Layout();
        rig.Input.Update(0);
        rig.Down(KeyCode.Enter);
        Assert.That(outer.IsPressed, Is.True);
        rig.Page.Remove(outer);
        rig.Layout();
        rig.Input.Update(0);
        Assert.That(outer.IsPressed, Is.False);
        rig.Up(KeyCode.Enter);
    }
}
