using System.Collections.Generic;
using Buckminster.Input;
using Buckminster.Text;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

// The basic widgets: what the factories set up, and when a button activates.
[TestFixture]
public class UiWidgetTests : UiInputFixture
{
    private static (UiInputRig Rig, Node Button, List<UiUser> Activations) Button(bool navigation = false)
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = navigation;
        List<UiUser> activations = new List<UiUser>();
        Node button = Widgets.Button(rig.Root, new InputButton { Activated = activations.Add });
        button.Slot = new UiPlaceSlot(UiTest.R(0, 0, 50, 50));
        rig.Page.Add(button);
        rig.Layout();
        rig.Input.Update(0);
        return (rig, button, activations);
    }

    [Test]
    public void Button_ActivatesOnAReleaseOverIt_NotOneDraggedOff()
    {
        (UiInputRig rig, Node _, List<UiUser> activations) = Button();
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
        (UiInputRig rig, Node button, List<UiUser> activations) = Button(navigation: true);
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
        (UiInputRig rig, Node button, List<UiUser> activations) = Button(navigation: true);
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
        (UiInputRig rig, Node button, List<UiUser> _) = Button();
        rig.Root.Fonts = fonts;
        rig.Root.Theme = Theme.CreateDefault();
        button.Layout = new LayoutStack(Axis.Vertical);
        button.Add(Widgets.Label(rig.Root, "Start"));
        rig.Layout();
        SemanticTree tree = rig.Input.SemanticsOf(rig.Surface);
        SemanticNode found = tree.Get(SemanticRole.Button, "Start");
        Assert.That(found.Node, Is.SameAs(button));
        Assert.That(button.EffectiveStyle, Is.SameAs(rig.Root.Theme.Button));
        Assert.That((button.Hit, button.Focusable), Is.EqualTo((HitMode.Self, Focusable.Navigation)));
        Node panel = Widgets.Panel(rig.Root);
        Assert.That(panel.EffectiveStyle, Is.SameAs(rig.Root.Theme.Panel));
    }
}
