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
        return new Theme
        {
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
