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

    private static StyleBox Thumbish()
    {
        return new StyleBox { Normal = new StyleLook { Fill = Thumb }, Hovered = new StyleLook { Fill = ThumbHovered }, Pressed = new StyleLook { Fill = ThumbPressed } };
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
            SliderParts = new StyleSlider { Width = 100, Thickness = 4, ThumbSize = 10, Track = Box(Track), Fill = Box(Fill), Thumb = Thumbish() },
            ScrollBar = new StyleScrollBar { Thickness = 10, MinThumb = 10, Track = Box(Track), Thumb = Thumbish() },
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
        node.LayoutParams = new UiPlaceParams(UiTest.R(x, y, width, height));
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

// Sliders: dragging, stepping, coercion, assistive tech and the thumb's look.
[TestFixture]
public class UiSliderTests : UiInputFixture
{
    // A slider 110 wide: its thumb (10) travels 100, so x = 5 + value * 100 over the range 0..1.
    private static (UiInputRig Rig, Node Node, LayoutSlider Slider) Slider(bool navigation = false)
    {
        UiInputRig rig = UiWidgetLooks.Rig(navigation);
        LayoutSlider slider = new LayoutSlider();
        Node node = UiWidgetLooks.Place(rig, Widgets.Slider(rig.Root, slider), 0, 0, 110, 10);
        rig.Layout();
        rig.Input.Update(0);
        return (rig, node, slider);
    }

    [Test]
    public void Slider_APressOnTheThumbKeepsItsGrip_OneOnTheTrackJumps_AndEachDragCommitsOnce()
    {
        (UiInputRig rig, Node _, LayoutSlider slider) = Slider();
        List<double> committed = new List<double>();
        slider.Value.Committed = committed.Add;
        rig.Press(8, 5);
        Assert.That(slider.Value.Value, Is.EqualTo(0), "a press on the thumb doesn't move it");
        rig.Move(58, 5);
        Assert.That(slider.Value.Value, Is.EqualTo(0.5).Within(1e-6), "it follows from where it was taken");
        rig.Release(58, 5);
        rig.Press(85, 5);
        Assert.That(slider.Value.Value, Is.EqualTo(0.8).Within(1e-6), "a press on the track jumps there");
        rig.Move(95, 5);
        rig.Release(95, 5);
        Assert.That(committed, Is.EqualTo(new[] { 0.5, 0.9 }).Within(1e-6));
    }

    [Test]
    public void Slider_AnotherButtonDuringADrag_Reverts()
    {
        (UiInputRig rig, Node _, LayoutSlider slider) = Slider();
        rig.Press(5, 5);
        rig.Move(55, 5);
        rig.Press(55, 5, MouseButton.Right);
        Assert.That(slider.Value.Value, Is.EqualTo(0));
        rig.Move(80, 5);
        Assert.That(slider.Value.Value, Is.EqualTo(0), "the drag is over");
    }

    [Test]
    public void Slider_LeftAndRightStep_MirroredRightToLeft_WhileUpAndDownNavigate()
    {
        (UiInputRig rig, Node node, LayoutSlider slider) = Slider(navigation: true);
        Node below = rig.Button(rig.Page, "below", 0, 50);
        rig.Layout();
        slider.Range = new SliderRange(0, 10, 1);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(node));
        rig.Tap(KeyCode.ArrowRight);
        rig.Tap(KeyCode.ArrowRight);
        rig.Tap(KeyCode.ArrowLeft);
        Assert.That(slider.Value.Value, Is.EqualTo(1));
        node.Direction = Direction.Rtl;
        rig.Layout();
        rig.Tap(KeyCode.ArrowLeft);
        Assert.That(slider.Value.Value, Is.EqualTo(2), "in right-to-left, left is toward the end");
        rig.Tap(KeyCode.End);
        Assert.That(slider.Value.Value, Is.EqualTo(10));
        rig.Tap(KeyCode.PageDown);
        Assert.That(slider.Value.Value, Is.EqualTo(9), "a page is a tenth of the range");
        rig.Tap(KeyCode.Home);
        Assert.That(slider.Value.Value, Is.EqualTo(0));
        rig.Tap(KeyCode.ArrowDown);
        rig.Layout();
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(below));
    }

    [Test]
    public void Slider_KeepsItsValueAsSet_AndAppliesItCoerced()
    {
        (UiInputRig _, Node _, LayoutSlider slider) = Slider();
        slider.Value.Value = 7.3;
        slider.Range = new SliderRange(0, 5, 2);
        Assert.That((slider.Value.Value, slider.AppliedValue), Is.EqualTo((7.3, 5.0)), "Max is reachable off the steps");
        slider.Range = new SliderRange(1, 20, 2);
        Assert.That(slider.AppliedValue, Is.EqualTo(7), "snapped to steps from Min");
        Assert.Throws<ArgumentOutOfRangeException>(() => slider.Range = new SliderRange(2, 1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => slider.Value.Value = double.NaN);
    }

    [Test]
    public void Slider_ByTouch_DragsOnlyAlongItsTrack()
    {
        (UiInputRig rig, Node _, LayoutSlider slider) = Slider();
        Pointer finger = rig.Input.PrimaryUser.AddPointer(PointerKind.Touch);
        rig.Press(5, 5, pointer: finger);
        rig.Move(5, 40, pointer: finger);
        rig.Move(7, 60, pointer: finger);
        Assert.That(slider.Value.Value, Is.EqualTo(0), "a swipe across it isn't a drag");
        rig.Release(7, 60, pointer: finger);
        rig.Press(5, 5, pointer: finger);
        rig.Move(55, 5, pointer: finger);
        Assert.That(slider.Value.Value, Is.EqualTo(0.5).Within(1e-6));
        rig.Release(55, 5, pointer: finger);
    }

    [Test]
    public void Slider_ASecondTouchWaitsOutTheFirstsDrag()
    {
        (UiInputRig rig, Node _, LayoutSlider slider) = Slider();
        List<double> committed = new List<double>();
        slider.Value.Committed = committed.Add;
        Pointer first = rig.Input.PrimaryUser.AddPointer(PointerKind.Touch);
        Pointer second = rig.Input.PrimaryUser.AddPointer(PointerKind.Touch);
        rig.Press(5, 5, pointer: first);
        rig.Press(80, 5, pointer: second);
        rig.Move(55, 5, pointer: first);
        rig.Move(30, 5, pointer: second);
        Assert.That(slider.Value.Value, Is.EqualTo(0.5).Within(1e-6));
        rig.Release(30, 5, pointer: second);
        rig.Release(55, 5, pointer: first);
        Assert.That(committed, Is.EqualTo(new[] { 0.5 }).Within(1e-6));
    }

    [Test]
    public void Slider_AssistiveTechSetsAndStepsIt()
    {
        (UiInputRig rig, Node node, LayoutSlider slider) = Slider();
        slider.Range = new SliderRange(0, 10, 2);
        rig.Input.Perform(node, SemanticAction.SetValue, 5, "");
        Assert.That(slider.Value.Value, Is.EqualTo(6), "an assistive value is coerced like the user's");
        rig.Input.Perform(node, SemanticAction.Increment, 0, "");
        Assert.That(slider.Value.Value, Is.EqualTo(8));
        SemanticNode described = rig.Input.SemanticsOf(rig.Surface).Get(SemanticRole.Slider);
        Assert.That(described.Range, Is.EqualTo(new SemanticRange(8, 0, 10, 2)));
    }

    [Test]
    public void Slider_TheThumbHoversAndPressesOnItsOwn()
    {
        (UiInputRig rig, Node node, LayoutSlider _) = Slider();
        rig.Move(80, 5);
        Assert.That(UiWidgetLooks.Fills(node), Does.Contain(UiWidgetLooks.Thumb).And.Not.Contain(UiWidgetLooks.ThumbHovered), "over the track, not the thumb");
        rig.Move(5, 5);
        Assert.That(UiWidgetLooks.Fills(node), Does.Contain(UiWidgetLooks.ThumbHovered));
        rig.Press(5, 5);
        Assert.That(UiWidgetLooks.Fills(node), Does.Contain(UiWidgetLooks.ThumbPressed));
        rig.Release(5, 5);
        rig.Move(150, 150);
        Assert.That(UiWidgetLooks.Fills(node), Does.Contain(UiWidgetLooks.Thumb));
        Node other = rig.Box(rig.Page, 0, 100, 50, 50);
        rig.Layout();
        rig.Press(10, 110);
        rig.Move(5, 5);
        Assert.That(UiWidgetLooks.Fills(node), Does.Contain(UiWidgetLooks.Thumb).And.Not.Contain(UiWidgetLooks.ThumbHovered), "nothing hovers while another node's press is under way");
        rig.Release(5, 5);
    }
}

// The scroll view's bar: where it sits, what hits it, and dragging and paging.
[TestFixture]
public class UiScrollBarTests : UiInputFixture
{
    // A 100x100 viewport over 400 of content: the thumb is 25 long and travels 75 for 300 of offset.
    private static (UiInputRig Rig, Node Scroll, LayoutScroll Layout) Scroll()
    {
        UiInputRig rig = UiWidgetLooks.Rig();
        LayoutScroll layout = new LayoutScroll();
        Node scroll = rig.Root.CreateNode();
        scroll.Layout = layout;
        UiWidgetLooks.Place(rig, scroll, 0, 0, 100, 100);
        Node content = rig.Root.CreateNode();
        content.Height = SizeSpec.Fixed(400);
        scroll.Add(content);
        rig.Layout();
        rig.Input.Update(0);
        return (rig, scroll, layout);
    }

    [Test]
    public void ScrollBar_IsReservedAndPaintedAtTheThemesWidth_UnlessTheViewSetsItsOwn()
    {
        (UiInputRig rig, Node scroll, LayoutScroll layout) = Scroll();
        Assert.That(layout.BarShown, Is.True);
        Assert.That(UiWidgetLooks.RectOf(scroll, UiWidgetLooks.Track), Is.EqualTo(UiTest.R(90, 0, 10, 100)));
        Assert.That(UiWidgetLooks.RectOf(scroll, UiWidgetLooks.Thumb), Is.EqualTo(UiTest.R(90, 0, 10, 25)));
        scroll.Direction = Direction.Rtl;
        rig.Layout();
        Assert.That(UiWidgetLooks.RectOf(scroll, UiWidgetLooks.Track).Min.X, Is.EqualTo(0), "at the inline end: the left, right to left");
        layout.BarThickness = 4;
        rig.Layout();
        Assert.That(UiWidgetLooks.RectOf(scroll, UiWidgetLooks.Track).Size.X, Is.EqualTo(4));
    }

    [Test]
    public void ScrollBar_TakesPresses_WhileTheViewsEmptySpacePassesThem()
    {
        UiInputRig rig = UiWidgetLooks.Rig();
        Node under = rig.Box(rig.Page, 0, 0, 200, 200);
        LayoutScroll layout = new LayoutScroll();
        Node scroll = rig.Root.CreateNode();
        scroll.Layout = layout;
        UiWidgetLooks.Place(rig, scroll, 0, 0, 100, 100);
        Node content = rig.Root.CreateNode();
        content.Height = SizeSpec.Fixed(400);
        content.Width = SizeSpec.Fixed(20);
        scroll.Add(content);
        rig.Layout();
        UiInputRecorder below = rig.Record(under, "under", UiInputRecorder.Join.Track);
        rig.Press(50, 50);
        rig.Release(50, 50);
        Assert.That(rig.Log, Has.Some.StartsWith("under press"), "the viewport's empty space isn't the view's");
        rig.Log.Clear();
        rig.Press(95, 90);
        rig.Release(95, 90);
        Assert.That(rig.Log, Has.None.StartsWith("under press"));
        Assert.That(layout.Offset.Value, Is.EqualTo(100), "a press on the track below the thumb moves a page");
    }

    [Test]
    public void ScrollBar_TheThumbDragsInProportion_AndAMouseDragOnTheContentDoesNot()
    {
        (UiInputRig rig, Node _, LayoutScroll layout) = Scroll();
        rig.Press(95, 10);
        rig.Move(95, 25);
        Assert.That(layout.Offset.Value, Is.EqualTo(60).Within(1e-4), "15 of 75 travel is a fifth of 300");
        rig.Move(95, 200);
        Assert.That(layout.Offset.Value, Is.EqualTo(300).Within(1e-4));
        rig.Release(95, 200);
        rig.Press(40, 50);
        rig.Move(40, 10);
        rig.Release(40, 10);
        Assert.That(layout.Offset.Value, Is.EqualTo(300).Within(1e-4));
    }

    [Test]
    public void ScrollBar_ShowsOnceTheContentGrowsPastTheView_AtAnUnchangedSize()
    {
        (UiInputRig rig, Node scroll, LayoutScroll layout) = Scroll();
        scroll.Children[0].Height = SizeSpec.Fixed(50);
        rig.Layout();
        Assert.That(UiWidgetLooks.Fills(scroll), Is.Empty);
        scroll.Children[0].Height = SizeSpec.Fixed(200);
        rig.Layout();
        Assert.That(UiWidgetLooks.RectOf(scroll, UiWidgetLooks.Thumb), Is.EqualTo(UiTest.R(90, 0, 10, 50)));
    }

    [Test]
    public void ScrollBar_LeavesPressesOnContentOverIt_ToTheContent()
    {
        (UiInputRig rig, Node scroll, LayoutScroll layout) = Scroll();
        scroll.Children[0].Layout = new UiPlaceLayout();
        Node wide = rig.Box(scroll.Children[0], 0, 0, 100, 100);
        wide.LayoutParams = new UiPlaceParams(UiTest.R(0, 0, 100, 100));
        rig.Layout();
        rig.Record(wide, "wide", UiInputRecorder.Join.Track);
        rig.Press(95, 90);
        rig.Release(95, 90);
        Assert.That(rig.Log, Has.Some.StartsWith("wide press"));
        Assert.That(layout.Offset.Value, Is.EqualTo(0), "the bar takes only presses on the view itself");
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

// Dropdowns: opening, choosing, closing, measuring and semantics.
[TestFixture]
public class UiDropdownTests : UiInputFixture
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

    private static readonly DropdownOption<int>[] Qualities = [new DropdownOption<int>(0, "Low"), new DropdownOption<int>(1, "Medium"), new DropdownOption<int>(2, "Very high")];

    private (UiInputRig Rig, Node Node, LayoutDropdown<int> Dropdown) Dropdown(bool navigation = false)
    {
        UiInputRig rig = UiWidgetLooks.Rig(navigation);
        rig.Root.Fonts = fonts;
        rig.Root.Theme = Theme.CreateDefault();
        LayoutDropdown<int> dropdown = new LayoutDropdown<int>(1) { Options = Qualities };
        // In a row, so it takes the width it asks for.
        Node row = UiWidgetLooks.Place(rig, rig.Root.CreateNode(), 10, 10, 180, 40);
        row.Layout = new LayoutStack(Axis.Horizontal);
        Node node = Widgets.Dropdown(rig.Root, dropdown);
        row.Add(node);
        rig.Layout();
        rig.Input.Update(0);
        return (rig, node, dropdown);
    }

    private static void Click(UiInputRig rig, Node node)
    {
        Vector2F at = (node.AbsoluteRect.Min + node.AbsoluteRect.Max) / 2;
        rig.Press(at.X, at.Y);
        rig.Release(at.X, at.Y);
        rig.Layout();
    }

    [Test]
    public void Dropdown_UnderAZoom_OpensAListAtItsZoom_AtLeastItsWidth()
    {
        UiInputRig rig = UiWidgetLooks.Rig(false);
        rig.Root.Fonts = fonts;
        rig.Root.Theme = Theme.CreateDefault();
        LayoutDropdown<int> dropdown = new LayoutDropdown<int>(1) { Options = Qualities };
        Node row = UiWidgetLooks.Place(rig, rig.Root.CreateNode(), 10, 10, 180, 40);
        row.Layout = new LayoutStack(Axis.Horizontal);
        row.Zoom = 0.5f;
        Node node = Widgets.Dropdown(rig.Root, dropdown);
        node.Width = SizeSpec.Fixed(300);
        row.Add(node);
        rig.Layout();
        rig.Input.Update(0);
        Click(rig, node);
        Node list = dropdown.Popup!.Content;
        Assert.That(list.EffectiveScale, Is.EqualTo(node.EffectiveScale));
        Assert.That(list.AbsoluteRect.Size.X, Is.GreaterThanOrEqualTo(node.AbsoluteRect.Size.X - 0.01f));
        Assert.That(node.AbsoluteRect.Size.X, Is.EqualTo(150).Within(0.01f));
    }

    [Test]
    public void Dropdown_OpensItsOptions_AndChoosingSetsTheValueAndCloses()
    {
        (UiInputRig rig, Node node, LayoutDropdown<int> dropdown) = Dropdown();
        Click(rig, node);
        Popup popup = dropdown.Popup!;
        Assert.That(popup, Is.Not.Null);
        Assert.That((popup.Owner, popup.Layer), Is.EqualTo((node, rig.Layer)));
        Assert.That(popup.Content.Children, Has.Count.EqualTo(3));
        Assert.That(popup.Content.Bounds.Min.Y, Is.GreaterThanOrEqualTo(node.Bounds.Max.Y), "below the dropdown");
        Click(rig, popup.Content.Children[2]);
        Assert.That((dropdown.Value.Value, dropdown.IsOpen, dropdown.Label), Is.EqualTo((2, false, "Very high")));
    }

    [Test]
    public void Dropdown_AnOutsidePressOrBackClosesIt_ChoosingNothing()
    {
        (UiInputRig rig, Node node, LayoutDropdown<int> dropdown) = Dropdown(navigation: true);
        Click(rig, node);
        rig.Press(190, 190);
        rig.Release(190, 190);
        Assert.That((dropdown.IsOpen, dropdown.Value.Value), Is.EqualTo((false, 1)));
        rig.Layout();
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(node));
        rig.Tap(KeyCode.Enter);
        rig.Layout();
        // The list's options are placed by that layout, and the next input call moves focus into it.
        rig.Input.Update(0.1);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(dropdown.Popup!.Content.Children[1]), "opened by navigation, focus starts on the chosen option");
        rig.Tap(KeyCode.Escape);
        rig.Layout();
        Assert.That((dropdown.IsOpen, dropdown.Value.Value), Is.EqualTo((false, 1)));
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(node), "focus comes back to the dropdown");
    }

    [Test]
    public void Dropdown_ItsListGoesWithIt_HoweverItGoes()
    {
        (UiInputRig rig, Node node, LayoutDropdown<int> dropdown) = Dropdown();
        Click(rig, node);
        node.Enabled = false;
        rig.Input.Update(0.1);
        Assert.That((dropdown.IsOpen, rig.Layer.Popups.Count), Is.EqualTo((false, 0)), "disabled");
        node.Enabled = true;
        Click(rig, node);
        node.Parent!.Remove(node);
        rig.Layout();
        rig.Input.Update(0.2);
        Assert.That((dropdown.IsOpen, rig.Layer.Popups.Count), Is.EqualTo((false, 0)), "removed");
        rig.Page.Children[0].Add(node);
        rig.Layout();
        Click(rig, node);
        rig.Layer.Close(dropdown.Popup!);
        Assert.That(() => dropdown.Close(), Throws.Nothing, "closed by the app");
        Click(rig, node);
        Assert.That(dropdown.IsOpen, Is.True, "and it opens again");
    }

    [Test]
    public void Dropdown_AssistiveTechExpandsAndCollapsesIt()
    {
        (UiInputRig rig, Node node, LayoutDropdown<int> dropdown) = Dropdown();
        rig.Input.Perform(node, SemanticAction.Expand, 0, "");
        Assert.That(dropdown.IsOpen, Is.True);
        rig.Layout();
        rig.Input.Perform(node, SemanticAction.Collapse, 0, "");
        Assert.That(dropdown.IsOpen, Is.False);
    }

    [Test]
    [RequiresCoreClr]
    public void Dropdown_AnEqualOptionsList_AllocatesNothing()
    {
        LayoutDropdown<int> dropdown = new LayoutDropdown<int>(1) { Options = Qualities };
        List<DropdownOption<int>> same = Qualities.ToList();
        dropdown.Options = same;
        long before = GC.GetAllocatedBytesForCurrentThread();
        dropdown.Options = same;
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero, "an equal list is checked before it's copied");
    }

    [Test]
    public void Dropdown_MeasuresToItsWidestLabel_AndShowsNothingForAnUnknownValue()
    {
        (UiInputRig rig, Node node, LayoutDropdown<int> dropdown) = Dropdown();
        float width = node.Bounds.Size.X;
        dropdown.Value.Value = 0;
        rig.Layout();
        Assert.That(node.Bounds.Size.X, Is.EqualTo(width), "choosing never resizes it");
        dropdown.Value.Value = 7;
        Assert.That(dropdown.Label, Is.Empty);
        dropdown.Options = Qualities.ToList();
        Assert.That(node.IsWidthMeasured, Is.True, "an equal list changes nothing");
        dropdown.Options = Qualities.Take(1).ToArray();
        Assert.That(node.IsWidthMeasured, Is.False);
        rig.Layout();
        Assert.That(node.Bounds.Size.X, Is.LessThan(width));
    }

    [Test]
    public void Dropdown_AChangeToItsOptionsWhileOpen_RebuildsTheList()
    {
        (UiInputRig rig, Node node, LayoutDropdown<int> dropdown) = Dropdown();
        Click(rig, node);
        dropdown.Options = Qualities.Take(2).ToArray();
        Assert.That(dropdown.Popup!.Content.Children, Has.Count.EqualTo(2));
    }

    [Test]
    public void Dropdown_IsAButtonWithItsChoiceAsValue_ExpandedWhileOpen()
    {
        (UiInputRig rig, Node node, LayoutDropdown<int> dropdown) = Dropdown();
        node.Semantics = new Semantics { Label = "Quality" };
        SemanticNode described = rig.Input.SemanticsOf(rig.Surface).Get(SemanticRole.Button, "Quality");
        Assert.That((described.Value, described.Expanded), Is.EqualTo(("Medium", (bool?)false)));
        Click(rig, node);
        SemanticTree tree = rig.Input.SemanticsOf(rig.Surface);
        Assert.That(tree.Get(SemanticRole.Button, "Quality").Expanded, Is.True);
        Assert.That(tree.Get(SemanticRole.ListItem, "Medium").Selected, Is.True);
    }
}
