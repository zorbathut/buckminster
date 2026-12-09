using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;
using Buckminster.Text;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

// Fills that tell each part and state apart in a draw list.
internal static class UiWidgetLooks
{
    public static readonly Color Off = Color.Linear(0.1f, 0, 0, 1);
    public static readonly Color OffDisabled = Color.Linear(0.15f, 0, 0, 1);
    public static readonly Color On = Color.Linear(0.2f, 0, 0, 1);
    public static readonly Color Mark = Color.Linear(0.3f, 0, 0, 1);
    public static readonly Color Track = Color.Linear(0, 0.1f, 0, 1);
    public static readonly Color Fill = Color.Linear(0, 0.2f, 0, 1);
    public static readonly Color Thumb = Color.Linear(0, 0.3f, 0, 1);
    public static readonly Color ThumbHovered = Color.Linear(0, 0.4f, 0, 1);
    public static readonly Color ThumbPressed = Color.Linear(0, 0.5f, 0, 1);

    private static StyleBox Box(Color fill)
    {
        return new StyleBox { Normal = new StyleLook { Fill = fill } };
    }

    public static Theme Theme()
    {
        StyleIndicator indicator = new StyleIndicator
        {
            Size = 10,
            Gap = 2,
            Off = new StyleBox { Normal = new StyleLook { Fill = Off }, Disabled = new StyleLook { Fill = OffDisabled } },
            On = Box(On),
            Mark = new StyleBox { Padding = new Thickness(2, 2, 2, 2), Normal = new StyleLook { Fill = Mark } },
        };
        return new Theme
        {
            CheckBoxParts = indicator,
            RadioParts = indicator,
            Progress = new StyleProgress { Width = 100, Thickness = 10, Track = Box(Track), Fill = Box(Fill) },
        };
    }

    public static Color[] Fills(Node node)
    {
        node.Root.Paint();
        return node.DrawList.Where(command => command.Kind == DrawCommandKind.Box).Select(command => command.Fill).ToArray();
    }

    // The rect of the box drawn in `fill`, in the node's coordinates.
    public static Rect2F RectOf(Node node, Color fill)
    {
        node.Root.Paint();
        return node.DrawList.Single(command => command.Kind == DrawCommandKind.Box && command.Fill == fill).Rect;
    }

    public static Node Place(UiInputRig rig, Node node, float x, float y, float width, float height)
    {
        node.Slot = new UiPlaceSlot(UiTest.R(x, y, width, height));
        rig.Page.Add(node);
        return node;
    }

    public static UiInputRig Rig(bool navigation = false)
    {
        UiInputRig rig = new UiInputRig();
        rig.Root.Theme = Theme();
        rig.Layer.Navigation = navigation;
        return rig;
    }
}

// Check boxes: toggling, controlled values, looks and semantics.
[TestFixture]
public class UiCheckBoxTests : UiInputFixture
{
    private static (UiInputRig Rig, Node Node, LayoutCheck Check) CheckBox(bool navigation = false)
    {
        UiInputRig rig = UiWidgetLooks.Rig(navigation);
        LayoutCheck check = new LayoutCheck();
        Node node = UiWidgetLooks.Place(rig, Widgets.CheckBox(rig.Root, check), 0, 0, 60, 20);
        rig.Layout();
        rig.Input.Update(0);
        return (rig, node, check);
    }

    [Test]
    public void CheckBox_AClickAndAcceptToggleIt()
    {
        (UiInputRig rig, Node _, LayoutCheck check) = CheckBox(navigation: true);
        rig.Press(40, 10);
        rig.Release(40, 10);
        Assert.That(check.Checked.Value, Is.True, "a click anywhere on the row");
        rig.Tap(KeyCode.Enter);
        Assert.That(check.Checked.Value, Is.False);
        rig.Press(40, 10);
        rig.Move(150, 150);
        rig.Release(150, 150);
        Assert.That(check.Checked.Value, Is.False, "a press dragged off does nothing");
    }

    [Test]
    public void CheckBox_Controlled_ShowsItsProposalUntilTheEcho()
    {
        (UiInputRig rig, Node _, LayoutCheck check) = CheckBox();
        check.Checked.Controlled = true;
        List<bool> asked = new List<bool>();
        check.Checked.UserChanged = (value, revision) => asked.Add(value);
        rig.Press(5, 5);
        rig.Release(5, 5);
        Assert.That((check.Checked.Value, check.Checked.IsPending, asked.Single()), Is.EqualTo((true, true, true)));
        check.Checked.Value = false;
        Assert.That(check.Checked.Value, Is.True, "a stale write waits for the echo");
        check.Checked.Value = true;
        Assert.That((check.Checked.Value, check.Checked.IsPending), Is.EqualTo((true, false)));
    }

    [Test]
    public void CheckBox_Checking_RepaintsTheIndicatorWithoutMeasuringAgain()
    {
        (UiInputRig rig, Node node, LayoutCheck check) = CheckBox();
        Assert.That(UiWidgetLooks.Fills(node), Is.EqualTo(new[] { UiWidgetLooks.Off }));
        check.Checked.Value = true;
        Assert.That(node.IsWidthMeasured, Is.True);
        Assert.That(UiWidgetLooks.Fills(node), Is.EqualTo(new[] { UiWidgetLooks.On, UiWidgetLooks.Mark }));
        Assert.That(UiWidgetLooks.RectOf(node, UiWidgetLooks.Mark), Is.EqualTo(UiTest.R(2, 7, 6, 6)), "the mark inset by its padding, in the indicator centred across the row");
    }

    [Test]
    public void CheckBox_Disabled_NeverTogglesAndShowsItsDisabledIndicator()
    {
        (UiInputRig rig, Node node, LayoutCheck check) = CheckBox(navigation: true);
        node.Enabled = false;
        rig.Press(5, 5);
        rig.Release(5, 5);
        rig.Tap(KeyCode.Enter);
        Assert.That(check.Checked.Value, Is.False);
        Assert.That(UiWidgetLooks.Fills(node), Is.EqualTo(new[] { UiWidgetLooks.OffDisabled }));
    }

    [Test]
    public void CheckBox_IsACheckBoxNamedByItsLabel_InTheRightToLeftCorner()
    {
        using FontLibrary fonts = new FontLibrary();
        (UiInputRig rig, Node node, LayoutCheck check) = CheckBox();
        rig.Root.Fonts = fonts;
        node.Add(Widgets.Label(rig.Root, "Sound"));
        check.Checked.Value = true;
        rig.Layout();
        SemanticNode found = rig.Input.SemanticsOf(rig.Surface).Get(SemanticRole.CheckBox, "Sound");
        Assert.That((found.Node, found.Toggled), Is.EqualTo((node, (SemanticToggled?)SemanticToggled.True)));
        Assert.That(node.Children[0].Bounds.Min.X, Is.EqualTo(12), "the label after the indicator and its gap");
        Assert.That(node.EffectiveStyle, Is.SameAs(rig.Root.Theme.CheckBox));
        node.Direction = Direction.Rtl;
        rig.Layout();
        Assert.That(UiWidgetLooks.RectOf(node, UiWidgetLooks.On).Max.X, Is.EqualTo(node.Bounds.Size.X), "the indicator at the inline start, on the right");
    }
}

// Radio groups: choosing, arrows inside the group, and what arriving focus doesn't do.
[TestFixture]
public class UiRadioTests : UiInputFixture
{
    private static (UiInputRig Rig, RadioGroup<string> Group, Node[] Buttons, Node Before, Node After) Group(string initial = "a")
    {
        UiInputRig rig = UiWidgetLooks.Rig(navigation: true);
        Node before = rig.Button(rig.Page, "before", 0, 0, 40, 10);
        RadioGroup<string> group = new RadioGroup<string>(initial);
        Node node = UiWidgetLooks.Place(rig, Widgets.RadioGroup(rig.Root, group), 0, 20, 60, 60);
        node.Layout = new LayoutStack(Axis.Vertical);
        string[] values = ["a", "b", "c"];
        Node[] buttons = values.Select(value =>
        {
            Node button = Widgets.Radio(rig.Root, new LayoutRadio<string>(group, value));
            node.Add(button);
            return button;
        }).ToArray();
        Node after = rig.Button(rig.Page, "after", 0, 100, 40, 10);
        rig.Layout();
        rig.Input.Update(0);
        return (rig, group, buttons, before, after);
    }

    private static bool[] Checked(Node[] buttons)
    {
        return buttons.Select(button => ((LayoutRadio<string>)button.Layout!).IsChecked).ToArray();
    }

    [Test]
    public void Radio_AClickChoosesIt_AndTheOthersRepaint()
    {
        (UiInputRig rig, RadioGroup<string> group, Node[] buttons, Node _, Node _) = Group();
        Assert.That(Checked(buttons), Is.EqualTo(new[] { true, false, false }));
        Assert.That(UiWidgetLooks.Fills(buttons[0]), Is.EqualTo(new[] { UiWidgetLooks.On, UiWidgetLooks.Mark }));
        rig.Press(5, buttons[1].Bounds.Min.Y + 25);
        rig.Release(5, buttons[1].Bounds.Min.Y + 25);
        Assert.That(group.Value.Value, Is.EqualTo("b"));
        Assert.That(Checked(buttons), Is.EqualTo(new[] { false, true, false }));
        Assert.That(UiWidgetLooks.Fills(buttons[0]), Is.EqualTo(new[] { UiWidgetLooks.Off }), "the old choice repaints");
        group.Value.Value = "z";
        Assert.That(Checked(buttons), Is.EqualTo(new[] { false, false, false }), "a value no button has checks none");
    }

    [Test]
    public void Radio_ArrowsAlongTheGroupChoose_AndLeaveAtTheEnds()
    {
        (UiInputRig rig, RadioGroup<string> group, Node[] buttons, Node before, Node after) = Group();
        UiUser user = rig.Input.PrimaryUser;
        Assert.That(user.Focused, Is.SameAs(before));
        rig.Tap(KeyCode.ArrowDown);
        Assert.That(user.Focused, Is.SameAs(buttons[0]));
        Assert.That(group.Value.Value, Is.EqualTo("a"), "focus arriving chooses nothing");
        group.Value.Value = "c";
        rig.Tap(KeyCode.ArrowDown);
        rig.Layout();
        Assert.That((user.Focused, group.Value.Value), Is.EqualTo((buttons[1], "b")));
        rig.Tap(KeyCode.ArrowDown);
        rig.Layout();
        Assert.That((user.Focused, group.Value.Value), Is.EqualTo((buttons[2], "c")));
        rig.Tap(KeyCode.ArrowRight);
        rig.Layout();
        Assert.That((user.Focused, group.Value.Value), Is.EqualTo((buttons[2], "c")), "across the axis isn't the group's");
        rig.Tap(KeyCode.ArrowDown);
        rig.Layout();
        Assert.That((user.Focused, group.Value.Value), Is.EqualTo((after, "c")), "past the last button, navigation carries on out");
        rig.Tap(KeyCode.ArrowUp);
        rig.Layout();
        Assert.That(group.Value.Value, Is.EqualTo("c"), "coming back in chooses nothing");
    }

    [Test]
    public void Radio_ButtonsComeAndGoWithTheTree()
    {
        (UiInputRig rig, RadioGroup<string> group, Node[] buttons, Node _, Node _) = Group("b");
        Node groupNode = group.Node!;
        groupNode.Remove(buttons[1]);
        Node again = Widgets.Radio(rig.Root, new LayoutRadio<string>(group, "b"));
        groupNode.Add(again);
        rig.Layout();
        Assert.That(((LayoutRadio<string>)again.Layout!).IsChecked, Is.True);
        Assert.That(((LayoutRadio<string>)buttons[1].Layout!).IsChecked, Is.False, "outside its group's node, a button shows nothing");
        Assert.Throws<InvalidOperationException>(() => Widgets.RadioGroup(rig.Root, group), "a group binds once");
    }

    [Test]
    public void Radio_IsARadioGroupOfRadioButtons()
    {
        (UiInputRig rig, RadioGroup<string> _, Node[] buttons, Node _, Node _) = Group("b");
        SemanticTree tree = rig.Input.SemanticsOf(rig.Surface);
        SemanticNode group = tree.Get(SemanticRole.RadioGroup);
        SemanticNode[] options = tree.All(SemanticRole.RadioButton).ToArray();
        Assert.That(options.Select(option => option.Toggled), Is.EqualTo(new SemanticToggled?[] { SemanticToggled.False, SemanticToggled.True, SemanticToggled.False }));
        Assert.That(options.All(option => option.Parent == group), Is.True);
    }
}

// Progress bars: the fill, clamping and what assistive tech hears.
[TestFixture]
public class UiProgressTests : UiInputFixture
{
    [Test]
    public void Progress_FillsFromTheInlineStart_Clamped()
    {
        UiInputRig rig = UiWidgetLooks.Rig();
        LayoutProgress progress = new LayoutProgress { Max = 10, Value = 4 };
        Node node = UiWidgetLooks.Place(rig, Widgets.Progress(rig.Root, progress), 0, 0, 100, 10);
        rig.Layout();
        Assert.That(UiWidgetLooks.RectOf(node, UiWidgetLooks.Fill), Is.EqualTo(UiTest.R(0, 0, 40, 10)));
        node.Direction = Direction.Rtl;
        rig.Layout();
        Assert.That(UiWidgetLooks.RectOf(node, UiWidgetLooks.Fill), Is.EqualTo(UiTest.R(60, 0, 40, 10)));
        progress.Value = 12;
        Assert.That(progress.Fraction, Is.EqualTo(1));
        progress.Min = 20;
        Assert.That(progress.Fraction, Is.EqualTo(0), "Max below Min shows empty");
        progress.Min = 0;
        SemanticNode described = rig.Input.SemanticsOf(rig.Surface).Get(SemanticRole.ProgressIndicator);
        Assert.That(described.Range, Is.EqualTo(new SemanticRange(10, 0, 10, 0)));
        Assert.That(described.Actions, Does.Not.Contain(SemanticAction.SetValue));
    }
}
