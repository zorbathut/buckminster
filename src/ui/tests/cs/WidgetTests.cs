using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;
using Buckminster.Text;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

// The basic widgets: what the factories set up, and when a button activates.
[TestFixture]
public class UiWidgetTests : UiInputFixture
{
    private static (UiInputRig Rig, UiNode Button, List<UiUser> Activations) Button(bool navigation = false)
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = navigation;
        List<UiUser> activations = new List<UiUser>();
        UiStack button = new UiStack(Axis.Vertical);
        Widgets.Button(button, new InputButton { Activated = activations.Add });
        button.LayoutParams = new UiPlaceParams(UiTest.R(0, 0, 50, 50));
        rig.Page.Add(button);
        rig.Layout();
        rig.Input.Update(0);
        return (rig, button, activations);
    }

    [Test]
    public void Button_ActivatesOnAReleaseOverIt_NotOneDraggedOff()
    {
        (UiInputRig rig, UiNode _, List<UiUser> activations) = Button();
        rig.Press(10, 10);
        Assert.That(activations, Is.Empty, "a press alone does nothing");
        rig.Release(10, 10);
        Assert.That(activations, Is.EqualTo(new[] { rig.Input.PrimaryUser }));
        rig.Press(10, 10);
        rig.Move(100, 100);
        rig.Release(100, 100);
        Assert.That(activations, Has.Count.EqualTo(1));
        rig.Press(10, 10, MouseButton.Right);
        rig.Release(10, 10, MouseButton.Right);
        Assert.That(activations, Has.Count.EqualTo(1), "only the primary button");
    }

    [Test]
    public void Button_ActivatesOnAccept_AndNeverDisabled()
    {
        (UiInputRig rig, UiNode button, List<UiUser> activations) = Button(navigation: true);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(button));
        rig.Tap(KeyCode.Enter);
        Assert.That(activations, Has.Count.EqualTo(1));
        rig.Down(KeyCode.Enter);
        rig.Up(KeyCode.Enter, cancelled: true);
        Assert.That(activations, Has.Count.EqualTo(1), "a cancelled release doesn't activate");
        button.Enabled = false;
        rig.Tap(KeyCode.Enter);
        rig.Press(10, 10);
        rig.Release(10, 10);
        Assert.That(activations, Has.Count.EqualTo(1));
    }

    [Test]
    public void Button_ActivatesForTheUserWhoseAcceptItWas()
    {
        (UiInputRig rig, UiNode button, List<UiUser> activations) = Button(navigation: true);
        UiUser second = rig.Input.AddUser();
        rig.Input.Update(0);
        Assert.That(second.Focused, Is.SameAs(button));
        rig.Input.Navigate(second, NavAction.Accept, NavPhase.Pressed, false);
        rig.Input.Navigate(second, NavAction.Accept, NavPhase.Released, false);
        Assert.That(activations, Is.EqualTo(new[] { second }));
    }

    [Test]
    public void Button_IsAButtonNamedFromItsContent_InTheThemesLook()
    {
        using FontLibrary fonts = new FontLibrary();
        (UiInputRig rig, UiNode button, List<UiUser> _) = Button();
        rig.Root.Fonts = fonts;
        rig.Root.Theme = Theme.CreateDefault();
        button.Add(new UiLabel("Start"));
        rig.Layout();
        SemanticTree tree = rig.Input.SemanticsOf(rig.Surface);
        SemanticNode found = tree.Get(SemanticRole.Button, "Start");
        Assert.That(found.Node, Is.SameAs(button));
        Assert.That(button.EffectiveStyle, Is.SameAs(rig.Root.Theme.Button));
        Assert.That((button.Hit, button.Focusable), Is.EqualTo((HitMode.Self, Focusable.Navigation)));
        UiStack panel = new UiStack(Axis.Vertical) { StyleSlot = StyleSlot.Panel };
        rig.Root.Join(panel);
        Assert.That(panel.EffectiveStyle, Is.SameAs(rig.Root.Theme.Panel));
    }
}

// Tooltips: when they show and go, where, and what assistive tech hears of them.
[TestFixture]
public class UiTooltipTests : UiInputFixture
{
    private FontLibrary fonts = null!;

    [SetUp]
    public void OpenFonts()
    {
        fonts = new FontLibrary();
    }

    [TearDown]
    public void CloseFonts()
    {
        fonts.Dispose();
    }

    private (UiInputRig Rig, UiNode Near, UiNode Far) Rig()
    {
        UiInputRig rig = new UiInputRig();
        rig.Root.Fonts = fonts;
        rig.Root.Theme = Theme.CreateDefault();
        UiNode near = rig.Box(rig.Page, 0, 0, 40, 40);
        near.Tooltip = new Tooltip("Near");
        UiNode far = rig.Box(rig.Page, 50, 0, 40, 40);
        far.Tooltip = new Tooltip("Far");
        rig.Layout();
        rig.Input.Update(0);
        return (rig, near, far);
    }

    private static Popup? Shown(UiInputRig rig)
    {
        return rig.Root.Layers[^1].PopupList.SingleOrDefault();
    }

    [Test]
    public void Tooltip_ShowsAfterTheDelay_BelowItsNode()
    {
        (UiInputRig rig, UiNode near, UiNode _) = Rig();
        rig.Move(10, 10);
        rig.Input.Update(0.4);
        Assert.That(Shown(rig), Is.Null);
        rig.Input.Update(0.5);
        Popup popup = Shown(rig)!;
        Assert.That(popup, Is.Not.Null);
        Assert.That((popup.Owner, popup.Placement.Target, popup.Placement.Side), Is.EqualTo((near, near, PlacementSide.Bottom)));
        Assert.That(popup.Content.EffectiveStyle, Is.SameAs(rig.Root.Theme.Tooltip.Box));
        Assert.That((popup.Content.Hit, popup.Content.Focusable), Is.EqualTo((HitMode.None, Focusable.None)));
        rig.Layout();
        Assert.That(rig.Input.PrimaryUser.Focused, Is.Null, "a tooltip takes no focus");
    }

    [Test]
    public void Tooltip_GoesOnLeaving_AndTheNextShowsAtOnce()
    {
        (UiInputRig rig, UiNode _, UiNode far) = Rig();
        rig.Move(10, 10);
        rig.Input.Update(1);
        Assert.That(Shown(rig), Is.Not.Null);
        rig.Move(60, 10);
        Assert.That(Shown(rig), Is.Null);
        rig.Input.Update(1.1);
        Assert.That(Shown(rig)?.Owner, Is.SameAs(far), "just after one went, the next waits only the reshow delay");
        rig.Move(150, 150);
        rig.Input.Update(3);
        rig.Move(60, 10);
        rig.Input.Update(3.1);
        Assert.That(Shown(rig), Is.Null, "long after, the full delay again");
    }

    [Test]
    public void Tooltip_GoesOnAPressOrEscape_UntilThePointerMovesOn()
    {
        (UiInputRig rig, UiNode _, UiNode _) = Rig();
        rig.Move(10, 10);
        rig.Input.Update(1);
        rig.Press(10, 10);
        Assert.That(Shown(rig), Is.Null);
        rig.Release(10, 10);
        rig.Input.Update(5);
        Assert.That(Shown(rig), Is.Null, "a press puts it away while the pointer stays");
        rig.Move(60, 10);
        rig.Input.Update(6);
        Assert.That(Shown(rig), Is.Not.Null);
        rig.Down(KeyCode.Escape);
        rig.Up(KeyCode.Escape);
        Assert.That(Shown(rig), Is.Null);
        rig.Input.Update(9);
        Assert.That(Shown(rig), Is.Null);
    }

    [Test]
    public void Tooltip_GoesInTheTopmostLayer_AndTouchShowsNone()
    {
        UiInputRig rig = new UiInputRig();
        rig.Root.Fonts = fonts;
        rig.Root.Theme = Theme.CreateDefault();
        Layer top = rig.Root.AddLayer("top", new UiBlank());
        UiNode near = rig.Box(rig.Page, 0, 0, 40, 40);
        near.Tooltip = new Tooltip(() => new UiBlank());
        rig.Layout();
        Pointer finger = rig.Input.PrimaryUser.AddPointer(PointerKind.Touch);
        rig.Move(10, 10, finger);
        rig.Input.Update(5);
        Assert.That(top.PopupList, Is.Empty, "touch shows no tooltips");
        rig.Move(10, 10);
        rig.Input.Update(10);
        Assert.That(top.PopupList, Has.Count.EqualTo(1));
        Assert.That(top.Popups, Is.Empty, "the app's list leaves the framework's tooltips out");
        Assert.That(rig.Layer.PopupList, Is.Empty);
    }

    [Test]
    public void Tooltip_TextIsTheNodesDescription_UnlessItHasOne()
    {
        (UiInputRig rig, UiNode near, UiNode far) = Rig();
        near.Semantics = new Semantics { Role = SemanticRole.Button };
        far.Semantics = new Semantics { Role = SemanticRole.Button, Description = "Own" };
        rig.Move(10, 10);
        rig.Input.Update(1);
        Assert.That(Shown(rig), Is.Not.Null);
        rig.Layout();
        SemanticTree tree = rig.Input.SemanticsOf(rig.Surface);
        Assert.That(tree.All().Single(node => node.Node == near).Description, Is.EqualTo("Near"));
        Assert.That(tree.All().Single(node => node.Node == far).Description, Is.EqualTo("Own"));
        Assert.That(tree.All().Where(node => node.Node == Shown(rig)!.Content), Is.Empty, "the tooltip itself is left out");
    }
    [Test]
    public void Tooltip_TakesNoKeysOrFocus_InANavigationLayer()
    {
        UiInputRig rig = new UiInputRig();
        rig.Root.Fonts = fonts;
        rig.Root.Theme = Theme.CreateDefault();
        rig.Layer.Navigation = true;
        List<UiUser> activations = new List<UiUser>();
        UiNode button = rig.Box(rig.Page, 0, 0, 40, 40);
        button.Behaviors.Add(new InputButton { Activated = activations.Add });
        button.Tooltip = new Tooltip(() =>
        {
            UiBlank focusable = new UiBlank();
            focusable.Focusable = Focusable.Navigation;
            return focusable;
        });
        rig.Layout();
        rig.Move(10, 10);
        rig.Input.Update(1);
        Assert.That(Shown(rig), Is.Not.Null);
        rig.Layout();
        rig.Input.Update(1.1);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.Null, "nothing in a tooltip takes focus");
        rig.Tap(KeyCode.Enter);
        Assert.That(activations, Is.Empty, "keys don't reach the hovered node through its tooltip");
    }

    [Test]
    public void Tooltip_ContentThatFailsToBuild_IsReported_AndInputGoesOn()
    {
        UiInputRig rig = new UiInputRig();
        rig.Root.Fonts = fonts;
        UiNode near = rig.Box(rig.Page, 0, 0, 40, 40);
        near.Tooltip = new Tooltip(() => throw new InvalidOperationException("no"));
        UiNode far = rig.Box(rig.Page, 50, 0, 40, 40);
        far.Tooltip = new Tooltip(() => near);
        rig.Layout();
        Scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("tooltip content"));
        rig.Move(10, 10);
        rig.Input.Update(1);
        rig.Input.Update(2);
        Assert.That(Shown(rig), Is.Null);
        Scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("isn't a detached node"));
        rig.Move(60, 10);
        rig.Input.Update(3);
        rig.Input.Update(4);
        Assert.That(Shown(rig), Is.Null);
    }

    [Test]
    public void Tooltip_ContentRebuiltEachFrame_StillShows()
    {
        (UiInputRig rig, UiNode near, UiNode _) = Rig();
        rig.Move(10, 10);
        for (int frame = 1; frame <= 10; frame++)
        {
            near.Tooltip = new Tooltip(() => new UiBlank());
            rig.Input.Update(frame * 0.1);
        }
        Assert.That(Shown(rig), Is.Not.Null, "a fresh closure every frame, as a reactive layer sets it, doesn't restart the delay");
    }

    [Test]
    public void Tooltip_ClosedByTheApp_WaitsForThePointerToMoveOn()
    {
        (UiInputRig rig, UiNode _, UiNode _) = Rig();
        rig.Move(10, 10);
        rig.Input.Update(1);
        Popup popup = Shown(rig)!;
        popup.Layer.Close(popup);
        rig.Input.Update(5);
        Assert.That(Shown(rig), Is.Null);
    }

    [Test]
    public void Tooltip_BackPutsAwayOnlyThatUsersTooltips()
    {
        (UiInputRig rig, UiNode _, UiNode _) = Rig();
        UiUser second = rig.Input.AddUser();
        rig.Move(10, 10);
        rig.Input.Update(1);
        rig.Input.Navigate(second, NavAction.Back, NavPhase.Pressed, false);
        rig.Input.Navigate(second, NavAction.Back, NavPhase.Released, false);
        Assert.That(Shown(rig), Is.Not.Null, "another user's Back");
        rig.Input.Navigate(rig.Input.PrimaryUser, NavAction.Back, NavPhase.Pressed, false);
        rig.Input.Navigate(rig.Input.PrimaryUser, NavAction.Back, NavPhase.Released, false);
        Assert.That(Shown(rig), Is.Null);
    }
}
