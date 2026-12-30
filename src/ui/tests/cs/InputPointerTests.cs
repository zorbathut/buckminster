using System;
using System.Collections.Generic;
using Buckminster.Input;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

// A root on a surface of a fresh input context, whose layer root places children at fixed rectangles: what the pointer tests drive.
internal sealed class UiInputRig
{
    public UiInputRig(float scale = 1)
    {
        Root = new UiRoot(new Vector2F(200, 200), scale, null, new Theme());
        Layer = Root.AddLayer("main", new UiNode());
        Page = Layer.Root;
        Page.Layout = new UiPlaceLayout();
        Input = new UiInput();
        Surface = Input.AddSurface();
        Input.Attach(Surface, Root);
    }

    public UiRoot Root { get; }

    public Layer Layer { get; }

    public UiNode Page { get; }

    public UiInput Input { get; }

    public UiSurface Surface { get; }

    public List<string> Log { get; } = new List<string>();

    // A node at (x, y, width, height) in its parent's content box; a hit target unless told otherwise.
    public UiNode Box(UiNode parent, float x, float y, float width, float height, HitMode hit = HitMode.Self)
    {
        UiNode node = new UiNode();
        node.Layout = new UiPlaceLayout();
        node.LayoutParams = new UiPlaceParams(UiTest.R(x, y, width, height));
        node.Hit = hit;
        parent.Add(node);
        return node;
    }

    public UiInputRecorder Record(UiNode node, string name, UiInputRecorder.Join join = UiInputRecorder.Join.None)
    {
        UiInputRecorder recorder = new UiInputRecorder(name, Log, join);
        node.Behaviors.Add(recorder);
        return recorder;
    }

    public void Layout()
    {
        Root.UpdateLayout();
    }

    public InputResult Press(float x, float y, MouseButton button = MouseButton.Left, Pointer? pointer = null)
    {
        return Input.PointerButton(Surface, pointer ?? Input.Mouse, button, true, false, new Vector2F(x, y), KeyModifiers.None);
    }

    public InputResult Release(float x, float y, MouseButton button = MouseButton.Left, Pointer? pointer = null, bool cancelled = false)
    {
        return Input.PointerButton(Surface, pointer ?? Input.Mouse, button, false, cancelled, new Vector2F(x, y), KeyModifiers.None);
    }

    public InputResult Move(float x, float y, Pointer? pointer = null)
    {
        return Input.PointerMove(Surface, pointer ?? Input.Mouse, new Vector2F(x, y), KeyModifiers.None);
    }

    public InputResult Wheel(float x, float y, float notches)
    {
        return Input.Wheel(Surface, Input.Mouse, new Vector2F(0, notches), new Vector2F(x, y), KeyModifiers.None);
    }
}

// Logs what its node's behaviour hears, as "name event"; joins each press as told.
internal sealed class UiInputRecorder : InputBehavior
{
    public enum Join
    {
        None,
        Track,
        Claim,
        ClaimInPreview,
    }

    private readonly string name;
    private readonly List<string> log;
    private readonly Join join;

    public UiInputRecorder(string name, List<string> log, Join join)
    {
        this.name = name;
        this.log = log;
        this.join = join;
    }

    public bool LogMoves { get; set; }

    public bool LogPreview { get; set; }

    public bool LogHover { get; set; }

    public PointerCapture? Capture { get; private set; }

    public PointerPress? LastPress { get; private set; }

    public override void PreviewPress(PointerPress press)
    {
        if (LogPreview)
        {
            log.Add($"{name} preview");
        }
        if (join == Join.ClaimInPreview)
        {
            Capture = press.Claim();
        }
    }

    public override void Press(PointerPress press)
    {
        LastPress = press;
        log.Add($"{name} press {press.ClickCount}");
        if (join == Join.Track)
        {
            press.Track();
        }
        else if (join == Join.Claim)
        {
            Capture = press.Claim();
        }
    }

    public override void Moved(PointerMotion motion)
    {
        if (LogMoves)
        {
            log.Add($"{name} move{(motion.Interaction ? " in interaction" : "")}");
        }
    }

    public override void ButtonChanged(PointerButtonChange change)
    {
        log.Add($"{name} button {change.Button} {(change.Pressed ? "down" : "up")}");
    }

    public override void Ended(PointerEnd end)
    {
        log.Add($"{name} end {end.Reason}{(end.Inside ? " inside" : "")}");
    }

    public override void Wheel(WheelTurn turn)
    {
        log.Add($"{name} wheel");
    }

    public override void Entered(Pointer pointer)
    {
        if (LogHover)
        {
            log.Add($"{name} enter");
        }
    }

    public override void Left(Pointer pointer)
    {
        if (LogHover)
        {
            log.Add($"{name} leave");
        }
    }
}

[TestFixture]
public class UiInputHitTests : UiInputFixture
{
    [Test]
    public void Results_FollowTheTargetNotTheHandlers()
    {
        UiInputRig rig = new UiInputRig();
        rig.Box(rig.Page, 10, 10, 50, 50);
        UiNode container = rig.Box(rig.Page, 0, 100, 200, 100, HitMode.Children);
        container.Enabled = false;
        rig.Layout();
        // A target with no behaviour at all still takes the press: the game mustn't fire through a panel.
        Assert.That(rig.Press(20, 20), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Release(20, 20), Is.EqualTo(InputResult.Used));
        // Empty space, and a disabled container that is only a grouping, are the game's.
        Assert.That(rig.Press(150, 50), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Release(150, 50), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Move(150, 150), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Wheel(150, 150, 1), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Wheel(20, 20, 1), Is.EqualTo(InputResult.Used));
    }

    [Test]
    public void HitOrder_IsPaintOrderReversed_AcrossSiblingsPopupsAndRoots()
    {
        UiInputRig rig = new UiInputRig();
        UiNode under = rig.Box(rig.Page, 0, 0, 100, 100);
        UiNode over = rig.Box(rig.Page, 50, 50, 100, 100);
        UiNode popup = new UiNode();
        popup.Width = SizeSpec.Fixed(20);
        popup.Height = SizeSpec.Fixed(20);
        popup.Hit = HitMode.Self;
        rig.Layer.Open(popup, under, new Placement(under, PlacementSide.Bottom, Align.Start, new Vector2F(0, -30), false, false));
        // A second root attached later is above the first.
        UiRoot hud = new UiRoot(new Vector2F(200, 200), 1, null, new Theme());
        UiNode hudPage = hud.AddLayer("hud", new UiNode()).Root;
        hudPage.Layout = new UiPlaceLayout();
        UiNode badge = new UiNode();
        badge.Layout = new UiPlaceLayout();
        badge.LayoutParams = new UiPlaceParams(UiTest.R(140, 140, 20, 20));
        badge.Hit = HitMode.Self;
        hudPage.Add(badge);
        rig.Input.Attach(rig.Surface, hud);
        rig.Layout();
        hud.UpdateLayout();
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(10, 10)).Target, Is.SameAs(under));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(60, 60)).Target, Is.SameAs(over));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(5, 75)).Target, Is.SameAs(popup));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(145, 145)).Target, Is.SameAs(badge));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(190, 10)).Result, Is.EqualTo(InputResult.Unused));
    }

    [Test]
    public void HitTesting_SkipsNoneSubtreesAndHonoursClips()
    {
        UiInputRig rig = new UiInputRig();
        UiNode clipper = rig.Box(rig.Page, 0, 0, 50, 50, HitMode.Children);
        clipper.ClipChildren = true;
        UiNode spill = rig.Box(clipper, 30, 30, 50, 50);
        UiNode skipped = rig.Box(rig.Page, 100, 0, 50, 50, HitMode.None);
        rig.Box(skipped, 0, 0, 50, 50);
        rig.Layout();
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(40, 40)).Target, Is.SameAs(spill));
        // Drawn clipped away, so not hit.
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(60, 60)).Target, Is.Null);
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(110, 10)).Target, Is.Null);
    }

    [Test]
    public void HitTesting_StopsAtTheRootsRect()
    {
        UiInputRig rig = new UiInputRig();
        UiNode spill = rig.Box(rig.Page, 150, 150, 100, 100);
        rig.Layout();
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(190, 190)).Target, Is.SameAs(spill));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(210, 210)).Result, Is.EqualTo(InputResult.Unused), "drawn clipped away, so not hit");
    }

    [Test]
    public void HitTesting_FollowsTheRootsOrigin_AndTheBarsAroundItAreTheGames_UnlessAModalIsOpen()
    {
        UiInputRig rig = new UiInputRig();
        rig.Root.Origin = new Vector2I(50, 30);
        UiNode box = rig.Box(rig.Page, 0, 0, 20, 20);
        UiNode dialog = rig.Box(rig.Page, 100, 100, 50, 50);
        rig.Layout();
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(55, 35)).Target, Is.SameAs(box));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(10, 10)).Result, Is.EqualTo(InputResult.Unused), "the bars left of and above the root");
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(255, 235)).Result, Is.EqualTo(InputResult.Unused), "the bars right of and below it");
        Assert.That(box.AbsoluteRect, Is.EqualTo(UiTest.R(0, 0, 20, 20)), "geometry stays the root's own");
        Assert.That(box.SnappedRect, Is.EqualTo(UiTest.R(0, 0, 20, 20)));
        dialog.Modal = true;
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(10, 10)).Result, Is.EqualTo(InputResult.Blocked), "a modal blocks the game everywhere on its surface");
    }

    [Test]
    public void HitTesting_FollowsTheScrollOffset()
    {
        UiInputRig rig = new UiInputRig();
        UiNode viewport = rig.Box(rig.Page, 0, 0, 100, 100, HitMode.Children);
        LayoutScroll scroll = new LayoutScroll();
        viewport.Layout = scroll;
        UiNode content = new UiNode();
        content.Layout = new UiPlaceLayout();
        content.Height = SizeSpec.Fixed(400);
        viewport.Add(content);
        UiNode row = rig.Box(content, 0, 200, 100, 20);
        scroll.Offset.Value = 150;
        rig.Layout();
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(10, 55)).Target, Is.SameAs(row));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(10, 205)).Target, Is.Null);
    }

    // Drawing rounds edges to physical pixels, so hit-testing does too: at 1.25 the edge between two logical-unit boxes lands mid-pixel, and the pixel goes to whichever box is drawn there.
    [Test]
    public void HitTesting_UsesTheSnappedEdgesDrawingUses()
    {
        UiInputRig rig = new UiInputRig(1.25f);
        UiNode left = rig.Box(rig.Page, 0, 0, 10.2f, 10);
        UiNode right = rig.Box(rig.Page, 10.2f, 0, 10, 10);
        rig.Layout();
        float edge = right.SnappedRect.Min.X * 1.25f;
        Assert.That(edge, Is.EqualTo(13).Within(0.001f));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(12.9f, 5)).Target, Is.SameAs(left));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(13, 5)).Target, Is.SameAs(right));
    }

    [Test]
    public void PopupInput_BubblesThroughItsOwner()
    {
        UiInputRig rig = new UiInputRig();
        UiNode button = rig.Box(rig.Page, 0, 0, 50, 20);
        UiNode menu = new UiNode();
        menu.Width = SizeSpec.Fixed(50);
        menu.Height = SizeSpec.Fixed(50);
        menu.Hit = HitMode.Self;
        rig.Layer.Open(menu, button, new Placement(button, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        rig.Record(menu, "menu").LogPreview = true;
        rig.Record(button, "button").LogPreview = true;
        rig.Record(rig.Page, "page").LogPreview = true;
        rig.Layout();
        rig.Press(10, 30);
        Assert.That(rig.Log, Is.EqualTo(new[] { "page preview", "button preview", "menu preview", "menu press 1", "button press 1", "page press 1" }));
    }

    [Test]
    public void IsButtonTaken_FollowsWhoOwnsTheInteraction_UntilItsLastRelease()
    {
        UiInputRig rig = new UiInputRig();
        rig.Box(rig.Page, 0, 0, 200, 50);
        rig.Layout();
        Pointer mouse = rig.Input.Mouse;
        // Below the panel: the game's, and so is a button joining it over the panel.
        Assert.That(rig.Press(10, 100), Is.EqualTo(InputResult.Unused));
        rig.Move(10, 10);
        rig.Press(10, 10, MouseButton.Right);
        Assert.That((rig.Input.IsButtonTaken(mouse, MouseButton.Left), rig.Input.IsButtonTaken(mouse, MouseButton.Right)), Is.EqualTo((false, false)));
        rig.Release(10, 10, MouseButton.Right);
        rig.Release(10, 10);
        // Over the panel: the UI's, a button joining it too, until each comes up.
        Assert.That(rig.Press(10, 10), Is.EqualTo(InputResult.Used));
        rig.Press(10, 10, MouseButton.Right);
        Assert.That((rig.Input.IsButtonTaken(mouse, MouseButton.Left), rig.Input.IsButtonTaken(mouse, MouseButton.Right), rig.Input.IsButtonTaken(mouse, MouseButton.Middle)), Is.EqualTo((true, true, false)));
        rig.Release(10, 10);
        Assert.That((rig.Input.IsButtonTaken(mouse, MouseButton.Left), rig.Input.IsButtonTaken(mouse, MouseButton.Right)), Is.EqualTo((false, true)));
        rig.Release(10, 10, MouseButton.Right, cancelled: true);
        Assert.That(rig.Input.IsButtonTaken(mouse, MouseButton.Right), Is.False);
    }

    [Test]
    public void Modal_BlocksWhatIsBeneathAndOutside()
    {
        UiInputRig rig = new UiInputRig();
        UiNode beneath = rig.Box(rig.Page, 0, 0, 200, 200);
        UiNode dialog = rig.Box(rig.Page, 50, 50, 100, 100, HitMode.Children);
        UiNode ok = rig.Box(dialog, 10, 10, 30, 20);
        dialog.Modal = true;
        rig.Layout();
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(65, 65)).Target, Is.SameAs(ok));
        Assert.That(rig.Press(10, 10), Is.EqualTo(InputResult.Blocked));
        Assert.That(rig.Release(10, 10), Is.EqualTo(InputResult.Blocked));
        // Inside the dialog's area, away from its controls: still blocked, never through to what's beneath.
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(140, 140)).Result, Is.EqualTo(InputResult.Blocked));
        dialog.Modal = false;
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(10, 10)).Target, Is.SameAs(beneath));
    }

    [Test]
    public void OutsidePress_HearsPressesElsewhereFirst_AndCanTakeThem()
    {
        UiInputRig rig = new UiInputRig();
        UiNode button = rig.Box(rig.Page, 0, 0, 50, 20);
        UiNode other = rig.Box(rig.Page, 100, 100, 50, 50);
        UiNode menu = new UiNode();
        menu.Width = SizeSpec.Fixed(50);
        menu.Height = SizeSpec.Fixed(50);
        menu.Hit = HitMode.Self;
        Popup popup = rig.Layer.Open(menu, button, new Placement(button, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        bool letThrough = false;
        popup.OutsidePress = pointer =>
        {
            rig.Log.Add("outside");
            return letThrough;
        };
        rig.Record(other, "other", UiInputRecorder.Join.Track);
        rig.Layout();
        rig.Press(10, 30);
        rig.Release(10, 30);
        Assert.That(rig.Log, Is.Empty);
        Assert.That(rig.Press(110, 110), Is.EqualTo(InputResult.Used));
        rig.Release(110, 110);
        Assert.That(rig.Log, Is.EqualTo(new[] { "outside" }));
        rig.Log.Clear();
        letThrough = true;
        rig.Press(110, 110);
        rig.Release(110, 110);
        Assert.That(rig.Log, Is.EqualTo(new[] { "outside", "other press 1", "other end Released inside" }));
    }
}

[TestFixture]
public class UiInputSequenceTests : UiInputFixture
{
    [Test]
    public void ReleaseOutside_EndsTheWinnerNotInside()
    {
        UiInputRig rig = new UiInputRig();
        UiNode button = rig.Box(rig.Page, 0, 0, 50, 50);
        rig.Record(button, "button", UiInputRecorder.Join.Track);
        rig.Layout();
        rig.Press(10, 10);
        rig.Move(100, 100);
        Assert.That(button.IsPressed, Is.False);
        rig.Release(100, 100);
        rig.Press(10, 10);
        Assert.That(button.IsPressed, Is.True);
        rig.Release(20, 20);
        Assert.That(rig.Log, Is.EqualTo(new[] { "button press 1", "button end Released", "button press 2", "button end Released inside" }));
    }

    [Test]
    public void UnclaimedRelease_GoesToTheTrackerNearestTheTarget()
    {
        UiInputRig rig = new UiInputRig();
        UiNode outer = rig.Box(rig.Page, 0, 0, 100, 100);
        UiNode inner = rig.Box(outer, 10, 10, 50, 50);
        rig.Record(outer, "outer", UiInputRecorder.Join.Track);
        rig.Record(inner, "inner", UiInputRecorder.Join.Track);
        rig.Layout();
        rig.Press(20, 20);
        rig.Release(20, 20);
        Assert.That(rig.Log, Is.EqualTo(new[] { "inner press 1", "outer press 1", "inner end Released inside", "outer end Claimed inside" }));
    }

    [Test]
    public void Claim_EndsTheOthersAndStopsThePress()
    {
        UiInputRig rig = new UiInputRig();
        UiNode outer = rig.Box(rig.Page, 0, 0, 100, 100);
        UiNode slider = rig.Box(outer, 10, 10, 50, 50);
        UiNode thumb = rig.Box(slider, 0, 0, 10, 10);
        rig.Record(thumb, "thumb", UiInputRecorder.Join.Track);
        rig.Record(slider, "slider", UiInputRecorder.Join.Claim);
        rig.Record(outer, "outer", UiInputRecorder.Join.Track);
        rig.Layout();
        rig.Press(12, 12);
        rig.Move(200, 200);
        Assert.That(slider.IsPressed, Is.True, "a claimant stays pressed wherever the pointer goes");
        rig.Release(200, 200);
        Assert.That(rig.Log, Is.EqualTo(new[] { "thumb press 1", "slider press 1", "thumb end Claimed", "slider end Released" }));
    }

    [Test]
    public void ClaimInPreview_TakesThePressBeforeDescendants()
    {
        UiInputRig rig = new UiInputRig();
        UiNode list = rig.Box(rig.Page, 0, 0, 100, 100);
        UiNode row = rig.Box(list, 0, 0, 100, 20);
        rig.Record(list, "list", UiInputRecorder.Join.ClaimInPreview).LogPreview = true;
        rig.Record(row, "row", UiInputRecorder.Join.Track);
        rig.Layout();
        rig.Press(5, 5);
        rig.Release(5, 5);
        Assert.That(rig.Log, Is.EqualTo(new[] { "list preview", "list end Released inside" }));
    }

    [Test]
    public void TouchDragInAScroll_CancelsTheButton_ButAMouseDragNeverScrolls()
    {
        UiInputRig rig = new UiInputRig();
        UiNode viewport = rig.Box(rig.Page, 0, 0, 100, 100, HitMode.Children);
        LayoutScroll scroll = new LayoutScroll();
        viewport.Layout = scroll;
        UiNode content = new UiNode();
        content.Layout = new UiPlaceLayout();
        content.Height = SizeSpec.Fixed(400);
        viewport.Add(content);
        UiNode button = rig.Box(content, 0, 0, 100, 50);
        rig.Record(button, "button", UiInputRecorder.Join.Track);
        rig.Layout();
        rig.Press(10, 40);
        rig.Move(10, 10);
        rig.Release(10, 10);
        Assert.That(scroll.Offset.Value, Is.EqualTo(0));
        Assert.That(rig.Log, Is.EqualTo(new[] { "button press 1", "button end Released inside" }));
        rig.Log.Clear();
        Pointer finger = rig.Input.PrimaryUser.AddPointer(PointerKind.Touch);
        rig.Press(10, 40, pointer: finger);
        rig.Move(10, 37, pointer: finger);
        Assert.That(scroll.Offset.Value, Is.EqualTo(0), "within the slop, a tap is still a tap");
        rig.Move(10, 10, pointer: finger);
        rig.Release(10, 10, pointer: finger);
        Assert.That(scroll.Offset.Value, Is.EqualTo(30));
        Assert.That(rig.Log, Is.EqualTo(new[] { "button press 1", "button end Claimed" }));
    }

    [Test]
    public void ASecondButton_JoinsTheInteraction()
    {
        UiInputRig rig = new UiInputRig();
        UiNode button = rig.Box(rig.Page, 0, 0, 50, 50);
        rig.Record(button, "button", UiInputRecorder.Join.Track);
        rig.Layout();
        rig.Press(10, 10);
        Assert.That(rig.Press(100, 100, MouseButton.Right), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Release(100, 100, MouseButton.Right), Is.EqualTo(InputResult.Used));
        rig.Release(10, 10);
        Assert.That(rig.Log, Is.EqualTo(new[] { "button press 1", "button button Right down", "button button Right up", "button end Released inside" }));
    }

    [Test]
    public void EveryParticipant_EndsExactlyOnce()
    {
        // Each way an interaction can be cut short, with two participants, then the release that would otherwise end it.
        foreach (string way in new[] { "removed", "disabled", "modal", "cancelled" })
        {
            UiInputRig rig = new UiInputRig();
            UiNode outer = rig.Box(rig.Page, 0, 0, 100, 100);
            UiNode inner = rig.Box(outer, 0, 0, 50, 50);
            rig.Record(outer, "outer", UiInputRecorder.Join.Track);
            rig.Record(inner, "inner", UiInputRecorder.Join.Track);
            rig.Layout();
            rig.Press(10, 10);
            switch (way)
            {
                case "removed":
                    rig.Page.Remove(outer);
                    break;
                case "disabled":
                    outer.Enabled = false;
                    break;
                case "modal":
                    UiNode dialog = rig.Box(rig.Page, 150, 150, 40, 40);
                    dialog.Modal = true;
                    break;
            }
            rig.Layout();
            rig.Input.Update(1);
            rig.Release(10, 10, cancelled: way == "cancelled");
            rig.Input.Update(2);
            string reason = way switch
            {
                "removed" => "Removed",
                "disabled" => "Disabled",
                "modal" => "Inert",
                _ => "PointerCancelled",
            };
            Assert.That(rig.Log, Is.EqualTo(new[] { "inner press 1", "outer press 1", $"inner end {reason}", $"outer end {reason}" }), way);
        }
    }

    [Test]
    public void ACaptureThatOutlivesItsNode_KeepsDelivering()
    {
        UiInputRig rig = new UiInputRig();
        UiNode slot = rig.Box(rig.Page, 0, 0, 50, 50);
        UiInputRecorder recorder = rig.Record(slot, "slot", UiInputRecorder.Join.Claim);
        rig.Layout();
        rig.Press(10, 10);
        PointerCapture capture = recorder.Capture!;
        capture.OutlivesNode = true;
        List<string> afterwards = new List<string>();
        capture.Fallback = new InputSlots
        {
            Moving = motion => afterwards.Add($"move {motion.Position.X},{motion.Position.Y}"),
            Ending = end => afterwards.Add($"end {end.Reason} {(end.Node == null ? "nodeless" : "node")}"),
        };
        // The reconciler rebuilds the source mid-drag.
        rig.Page.Remove(slot);
        rig.Layout();
        rig.Move(120, 130);
        rig.Release(120, 130);
        Assert.That(rig.Log, Is.EqualTo(new[] { "slot press 1" }));
        Assert.That(afterwards, Is.EqualTo(new[] { "move 120,130", "end Released nodeless" }));
    }

    [Test]
    public void CaptureEvents_ReachTheBehavioursCurrentDelegates()
    {
        UiInputRig rig = new UiInputRig();
        UiNode node = rig.Box(rig.Page, 0, 0, 50, 50);
        InputSlots slots = new InputSlots { Pressed = press => press.Claim(), Ending = end => rig.Log.Add("first") };
        node.Behaviors.Add(slots);
        rig.Layout();
        rig.Press(10, 10);
        // A reactive layer reassigns its callbacks every frame; the interaction must reach the new ones.
        slots.Ending = end => rig.Log.Add("second");
        rig.Release(10, 10);
        Assert.That(rig.Log, Is.EqualTo(new[] { "second" }));
    }

    [Test]
    public void ClickCount_GrowsOnTheSameTarget_AndRestartsElsewhere()
    {
        UiInputRig rig = new UiInputRig();
        UiNode a = rig.Box(rig.Page, 0, 0, 50, 50);
        UiNode b = rig.Box(rig.Page, 50, 0, 50, 50);
        rig.Record(a, "a");
        rig.Record(b, "b");
        rig.Layout();
        rig.Input.Update(10);
        rig.Press(10, 10);
        rig.Release(10, 10);
        rig.Input.Update(10.2);
        rig.Press(11, 11);
        rig.Release(11, 11);
        rig.Input.Update(10.3);
        rig.Press(12, 10);
        rig.Release(12, 10);
        rig.Press(52, 10);
        rig.Release(52, 10);
        rig.Input.Update(11);
        rig.Press(52, 10);
        rig.Release(52, 10);
        Assert.That(rig.Log, Is.EqualTo(new[] { "a press 1", "a press 2", "a press 3", "b press 1", "b press 1" }));
    }

    [Test]
    public void AThrowingBehaviour_IsLoggedAndIsolated()
    {
        Scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("threw handling a press"));
        UiInputRig rig = new UiInputRig();
        UiNode outer = rig.Box(rig.Page, 0, 0, 100, 100);
        UiNode inner = rig.Box(outer, 0, 0, 50, 50);
        inner.Behaviors.Add(new InputSlots { Pressed = press => throw new InvalidOperationException("boom") });
        rig.Record(outer, "outer", UiInputRecorder.Join.Track);
        rig.Layout();
        Assert.That(rig.Press(10, 10), Is.EqualTo(InputResult.Used));
        rig.Release(10, 10);
        Assert.That(rig.Log, Is.EqualTo(new[] { "outer press 1", "outer end Released inside" }));
    }

    [Test]
    public void InputCalls_AreRefusedDuringLayout()
    {
        UiInputRig rig = new UiInputRig();
        UiProbeLayout probe = new UiProbeLayout();
        rig.Page.Layout = probe;
        Exception? refused = null;
        probe.OnArrange = context =>
        {
            try
            {
                rig.Move(1, 1);
            }
            catch (InvalidOperationException exception)
            {
                refused = exception;
            }
        };
        rig.Layout();
        Assert.That(refused, Is.Not.Null);
    }
}

[TestFixture]
public class UiInputOwnershipTests : UiInputFixture
{
    [Test]
    public void APressTheGameOwns_StaysTheGamesOverUi()
    {
        UiInputRig rig = new UiInputRig();
        UiNode panel = rig.Box(rig.Page, 100, 100, 100, 100);
        UiInputRecorder recorder = rig.Record(panel, "panel", UiInputRecorder.Join.Track);
        recorder.LogHover = true;
        recorder.LogMoves = true;
        rig.Layout();
        Assert.That(rig.Press(10, 10), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Move(150, 150), Is.EqualTo(InputResult.Unused));
        Assert.That(panel.IsHovered, Is.False);
        Assert.That(rig.Press(150, 150, MouseButton.Right), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Release(150, 150, MouseButton.Right), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Release(150, 150), Is.EqualTo(InputResult.Unused));
        Assert.That(rig.Log, Is.EqualTo(new[] { "panel enter" }), "hover returns once the game's press is over");
        Assert.That(panel.IsHovered, Is.True);
    }

    [Test]
    public void APressTheUiOwns_StaysTheUisOverTheWorld()
    {
        UiInputRig rig = new UiInputRig();
        UiNode panel = rig.Box(rig.Page, 0, 0, 50, 50);
        rig.Layout();
        Assert.That(rig.Press(10, 10), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Move(150, 150), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Release(150, 150), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Move(150, 150), Is.EqualTo(InputResult.Unused));
    }
}

[TestFixture]
public class UiInputHoverTests : UiInputFixture
{
    [Test]
    public void Hover_FollowsTheSceneUnderAStillPointer_AtUpdate()
    {
        UiInputRig rig = new UiInputRig();
        UiNode a = rig.Box(rig.Page, 0, 0, 50, 50);
        UiNode b = rig.Box(rig.Page, 100, 0, 50, 50);
        rig.Record(a, "a").LogHover = true;
        rig.Record(b, "b").LogHover = true;
        rig.Layout();
        rig.Move(10, 10);
        a.LayoutParams = new UiPlaceParams(UiTest.R(0, 100, 50, 50));
        b.LayoutParams = new UiPlaceParams(UiTest.R(0, 0, 50, 50));
        rig.Layout();
        // Layout fires nothing; the next input call or Update catches up.
        Assert.That(rig.Log, Is.EqualTo(new[] { "a enter" }));
        rig.Input.Update(1);
        Assert.That(rig.Log, Is.EqualTo(new[] { "a enter", "a leave", "b enter" }));
        rig.Page.Remove(b);
        rig.Input.Update(2);
        Assert.That(rig.Log, Is.EqualTo(new[] { "a enter", "a leave", "b enter", "b leave" }));
        Assert.That(b.IsHovered, Is.False);
    }

    [Test]
    public void EnterAndLeave_GoToEachNodeOnThePath()
    {
        UiInputRig rig = new UiInputRig();
        UiNode outer = rig.Box(rig.Page, 0, 0, 100, 100);
        UiNode inner = rig.Box(outer, 0, 0, 50, 50);
        rig.Record(outer, "outer").LogHover = true;
        rig.Record(inner, "inner").LogHover = true;
        rig.Layout();
        rig.Move(10, 10);
        rig.Move(70, 70);
        rig.Move(150, 150);
        Assert.That(rig.Log, Is.EqualTo(new[] { "outer enter", "inner enter", "inner leave", "outer leave" }));
    }

    [Test]
    public void DuringAnInteraction_OnlyWhatThePressHitIsHovered()
    {
        UiInputRig rig = new UiInputRig();
        UiNode button = rig.Box(rig.Page, 0, 0, 50, 50);
        UiNode other = rig.Box(rig.Page, 100, 0, 50, 50);
        rig.Record(button, "button", UiInputRecorder.Join.Track);
        rig.Layout();
        rig.Press(10, 10);
        rig.Move(110, 10);
        Assert.That(other.IsHovered, Is.False);
        Assert.That(button.IsHovered, Is.False);
        rig.Move(10, 10);
        Assert.That(button.IsHovered, Is.True);
        rig.Release(10, 10);
        rig.Move(110, 10);
        Assert.That(other.IsHovered, Is.True);
    }

    [Test]
    public void APointerMovingAcrossRoots_LeavesOneAndEntersTheOther()
    {
        UiInputRig rig = new UiInputRig();
        UiNode low = rig.Box(rig.Page, 0, 0, 100, 100);
        UiRoot hud = new UiRoot(new Vector2F(200, 200), 1, null, new Theme());
        UiNode hudPage = hud.AddLayer("hud", new UiNode()).Root;
        hudPage.Layout = new UiPlaceLayout();
        UiNode high = new UiNode();
        high.Layout = new UiPlaceLayout();
        high.LayoutParams = new UiPlaceParams(UiTest.R(50, 50, 50, 50));
        high.Hit = HitMode.Self;
        hudPage.Add(high);
        rig.Input.Attach(rig.Surface, hud);
        rig.Layout();
        hud.UpdateLayout();
        rig.Move(10, 10);
        Assert.That(low.IsHovered, Is.True);
        rig.Move(60, 60);
        Assert.That(low.IsHovered, Is.False);
        Assert.That(high.IsHovered, Is.True);
        rig.Input.PointerExited(rig.Surface, rig.Input.Mouse);
        Assert.That(high.IsHovered, Is.False);
    }
}

[TestFixture]
public class UiInputWheelTests : UiInputFixture
{
    [Test]
    public void Wheel_ScrollsTheNearestScroll_ThenChainsOutward()
    {
        UiInputRig rig = new UiInputRig();
        UiNode outerViewport = rig.Box(rig.Page, 0, 0, 100, 100, HitMode.Children);
        LayoutScroll outer = new LayoutScroll();
        outerViewport.Layout = outer;
        UiNode outerContent = new UiNode();
        outerContent.Layout = new UiPlaceLayout();
        outerContent.Height = SizeSpec.Fixed(200);
        outerViewport.Add(outerContent);
        // A target under everything, so the outermost edge still lands on UI.
        rig.Box(outerContent, 0, 0, 100, 200);
        UiNode innerViewport = rig.Box(outerContent, 0, 0, 100, 50, HitMode.Children);
        LayoutScroll inner = new LayoutScroll();
        inner.WheelStep = 10;
        innerViewport.Layout = inner;
        UiNode innerContent = new UiNode();
        innerContent.Layout = new UiPlaceLayout();
        innerContent.Height = SizeSpec.Fixed(65);
        innerViewport.Add(innerContent);
        rig.Box(innerContent, 0, 0, 100, 65);
        outer.WheelStep = 40;
        rig.Layout();
        // Rolling toward the user scrolls down: the inner list first, clamped at its end...
        Assert.That(rig.Wheel(10, 10, -1), Is.EqualTo(InputResult.Used));
        rig.Layout();
        Assert.That(inner.Offset.Value, Is.EqualTo(10));
        rig.Wheel(10, 10, -1);
        rig.Layout();
        Assert.That(inner.Offset.Value, Is.EqualTo(15));
        // ...then, with the inner one at its end, the outer.
        rig.Wheel(10, 10, -1);
        rig.Layout();
        Assert.That(inner.Offset.Value, Is.EqualTo(15));
        Assert.That(outer.Offset.Value, Is.EqualTo(40));
        // Past every edge the turn is still the UI's: a list's end never scrolls the world behind it.
        rig.Wheel(10, 10, -3);
        rig.Layout();
        Assert.That(outer.Offset.Value, Is.EqualTo(100));
        Assert.That(rig.Wheel(10, 10, -1), Is.EqualTo(InputResult.Used));
    }

    [Test]
    public void WheelNotchesOnAControlledScroll_BuildOnThePendingValue()
    {
        UiInputRig rig = new UiInputRig();
        UiNode viewport = rig.Box(rig.Page, 0, 0, 100, 100, HitMode.Children);
        LayoutScroll scroll = new LayoutScroll();
        scroll.WheelStep = 10;
        scroll.Offset.Controlled = true;
        viewport.Layout = scroll;
        UiNode content = new UiNode();
        content.Layout = new UiPlaceLayout();
        content.Height = SizeSpec.Fixed(400);
        viewport.Add(content);
        rig.Box(content, 0, 0, 100, 400);
        rig.Layout();
        rig.Wheel(10, 10, -1);
        rig.Wheel(10, 10, -1);
        rig.Wheel(10, 10, -1);
        Assert.That(scroll.Offset.Value, Is.EqualTo(30));
        // The app's reconciler, a frame behind, asserts what it last knew.
        scroll.Offset.Value = 0;
        rig.Layout();
        Assert.That(scroll.Offset.Value, Is.EqualTo(30));
        Assert.That(viewport.Children[0].Bounds.Min.Y, Is.EqualTo(-30));
    }

    [Test]
    public void UserScrolling_StartsFromTheShownOffset()
    {
        UiInputRig rig = new UiInputRig();
        UiNode viewport = rig.Box(rig.Page, 0, 0, 100, 100, HitMode.Children);
        LayoutScroll scroll = new LayoutScroll();
        scroll.WheelStep = 10;
        viewport.Layout = scroll;
        UiNode content = new UiNode();
        content.Layout = new UiPlaceLayout();
        content.Height = SizeSpec.Fixed(400);
        viewport.Add(content);
        rig.Box(content, 0, 0, 100, 400);
        scroll.Offset.Value = 10000;
        rig.Layout();
        rig.Wheel(10, 10, 1);
        Assert.That(scroll.Offset.Value, Is.EqualTo(290));
    }
}

// The cases the first review found: modality through popup owners, outside presses anywhere, several pointers, throws, and the tree changing mid-dispatch.
[TestFixture]
public class UiInputEdgeTests : UiInputFixture
{
    private static UiNode ModalPopup(UiInputRig rig, UiNode owner)
    {
        UiNode dialog = new UiNode();
        dialog.Width = SizeSpec.Fixed(60);
        dialog.Height = SizeSpec.Fixed(60);
        dialog.Hit = HitMode.Self;
        dialog.Modal = true;
        rig.Layer.Open(dialog, owner, new Placement(owner, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        return dialog;
    }

    [Test]
    public void AModalPopup_KeepsItsInertOwnerChainOutOfItsInput()
    {
        UiInputRig rig = new UiInputRig();
        UiNode owner = rig.Box(rig.Page, 0, 0, 50, 20);
        UiNode dialog = ModalPopup(rig, owner);
        rig.Record(rig.Page, "page", UiInputRecorder.Join.ClaimInPreview).LogPreview = true;
        rig.Record(owner, "owner", UiInputRecorder.Join.Track);
        rig.Record(dialog, "dialog", UiInputRecorder.Join.Track);
        rig.Layout();
        rig.Press(10, 30);
        rig.Release(10, 30);
        rig.Wheel(10, 30, 1);
        Assert.That(rig.Log, Is.EqualTo(new[] { "dialog press 1", "dialog end Released inside", "dialog wheel" }));
    }

    [Test]
    public void OutsidePress_HearsPressesOnTheGameAndOnABackdrop_AndTakingOneMakesItTheUis()
    {
        UiInputRig rig = new UiInputRig();
        UiNode owner = rig.Box(rig.Page, 0, 0, 50, 20);
        UiNode menu = new UiNode();
        menu.Width = SizeSpec.Fixed(50);
        menu.Height = SizeSpec.Fixed(50);
        menu.Hit = HitMode.Self;
        Popup popup = rig.Layer.Open(menu, owner, new Placement(owner, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        popup.OutsidePress = pointer =>
        {
            rig.Log.Add("outside");
            return false;
        };
        rig.Layout();
        // On the game: the menu hears it, keeps it, and the release pairs on the UI's side.
        Assert.That(rig.Press(150, 150), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Release(150, 150), Is.EqualTo(InputResult.Used));
        Assert.That(rig.Log, Is.EqualTo(new[] { "outside" }));
        rig.Log.Clear();
        // A modal in the layer below the popup: the backdrop press reaches the popup, which paints above the modal.
        UiNode dialog = rig.Box(rig.Page, 100, 100, 50, 50);
        dialog.Modal = true;
        popup.OutsidePress = pointer =>
        {
            rig.Log.Add("outside");
            return true;
        };
        rig.Layout();
        Assert.That(rig.Press(10, 190), Is.EqualTo(InputResult.Blocked));
        rig.Release(10, 190);
        Assert.That(rig.Log, Is.EqualTo(new[] { "outside" }));
        rig.Log.Clear();
        // A modal popup opened after it puts it beneath: inert, it hears nothing.
        ModalPopup(rig, owner);
        rig.Layout();
        Assert.That(rig.Press(10, 190), Is.EqualTo(InputResult.Blocked));
        Assert.That(rig.Log, Is.Empty);
    }

    [Test]
    public void TwoTouchesOnOneScroll_EachDragOnItsOwn()
    {
        UiInputRig rig = new UiInputRig();
        UiNode viewport = rig.Box(rig.Page, 0, 0, 100, 100, HitMode.Children);
        LayoutScroll scroll = new LayoutScroll();
        viewport.Layout = scroll;
        UiNode content = new UiNode();
        content.Layout = new UiPlaceLayout();
        content.Height = SizeSpec.Fixed(400);
        viewport.Add(content);
        rig.Box(content, 0, 0, 100, 400);
        rig.Layout();
        Pointer first = rig.Input.PrimaryUser.AddPointer(PointerKind.Touch);
        Pointer second = rig.Input.PrimaryUser.AddPointer(PointerKind.Touch);
        rig.Press(10, 90, pointer: first);
        rig.Move(10, 70, pointer: first);
        rig.Press(50, 90, pointer: second);
        rig.Move(10, 60, pointer: first);
        rig.Move(50, 80, pointer: second);
        rig.Release(10, 60, pointer: first);
        rig.Release(50, 80, pointer: second);
        Assert.That(scroll.Offset.Value, Is.EqualTo(40));
    }

    [Test]
    public void AThrowingBehaviour_LeavesOnlyItself()
    {
        Scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("threw handling a move"));
        UiInputRig rig = new UiInputRig();
        UiNode node = rig.Box(rig.Page, 0, 0, 50, 50);
        rig.Record(node, "steady", UiInputRecorder.Join.Track);
        node.Behaviors.Add(new InputSlots { Pressed = press => press.Track(), Moving = motion => throw new InvalidOperationException("boom"), Ending = end => rig.Log.Add("thrower end") });
        rig.Layout();
        rig.Press(10, 10);
        rig.Move(20, 20);
        rig.Move(30, 30);
        rig.Release(30, 30);
        Assert.That(rig.Log, Is.EqualTo(new[] { "steady press 1", "steady end Released inside" }));
    }

    [Test]
    public void ANodeTakenOutOfReachMidPress_HearsNoMore()
    {
        UiInputRig rig = new UiInputRig();
        UiNode outer = rig.Box(rig.Page, 0, 0, 100, 100);
        UiNode inner = rig.Box(outer, 0, 0, 50, 50);
        rig.Record(outer, "outer", UiInputRecorder.Join.Track);
        inner.Behaviors.Add(new InputSlots { Pressed = press => rig.Page.Remove(outer) });
        rig.Layout();
        rig.Press(10, 10);
        rig.Release(10, 10);
        Assert.That(rig.Log, Is.Empty);
    }

    [Test]
    public void AModalTheHitWalkCantSee_StillBlocks()
    {
        UiInputRig rig = new UiInputRig();
        rig.Box(rig.Page, 0, 0, 200, 200);
        UiNode hidden = rig.Box(rig.Page, 150, 150, 50, 50, HitMode.None);
        UiNode dialog = rig.Box(hidden, 0, 0, 50, 50);
        dialog.Modal = true;
        rig.Layout();
        Assert.That(rig.Press(10, 10), Is.EqualTo(InputResult.Blocked));
    }

    [Test]
    public void APress_CantBeJoinedAfterItsDispatch()
    {
        UiInputRig rig = new UiInputRig();
        UiNode node = rig.Box(rig.Page, 0, 0, 50, 50);
        UiInputRecorder recorder = rig.Record(node, "node");
        rig.Layout();
        rig.Press(10, 10);
        Assert.Throws<InvalidOperationException>(() => recorder.LastPress!.Track());
        Assert.Throws<InvalidOperationException>(() => recorder.LastPress!.Claim());
    }

    [Test]
    public void PressedClears_WhenAMoveClaims()
    {
        UiInputRig rig = new UiInputRig();
        UiNode viewport = rig.Box(rig.Page, 0, 0, 100, 100, HitMode.Children);
        viewport.Layout = new LayoutScroll();
        UiNode content = new UiNode();
        content.Layout = new UiPlaceLayout();
        content.Height = SizeSpec.Fixed(400);
        viewport.Add(content);
        UiNode button = rig.Box(content, 0, 0, 100, 100);
        rig.Record(button, "button", UiInputRecorder.Join.Track);
        rig.Layout();
        Pointer finger = rig.Input.PrimaryUser.AddPointer(PointerKind.Touch);
        rig.Press(10, 50, pointer: finger);
        Assert.That(button.IsPressed, Is.True);
        rig.Move(10, 20, pointer: finger);
        Assert.That(button.IsPressed, Is.False);
    }

    [Test]
    public void ClickCount_NeedsTheSlopAndTheTime()
    {
        UiInputRig rig = new UiInputRig();
        UiNode node = rig.Box(rig.Page, 0, 0, 100, 100);
        rig.Record(node, "n");
        rig.Layout();
        rig.Input.Update(5);
        rig.Press(10, 10);
        rig.Release(10, 10);
        // Within the time but past the slop.
        rig.Press(10 + UiInput.ClickSlop + 1, 10);
        rig.Release(10 + UiInput.ClickSlop + 1, 10);
        // Within the slop but past the time.
        rig.Input.Update(5 + UiInput.ClickTime + 0.1);
        rig.Press(10 + UiInput.ClickSlop + 1, 10);
        rig.Release(10 + UiInput.ClickSlop + 1, 10);
        Assert.That(rig.Log, Is.EqualTo(new[] { "n press 1", "n press 1", "n press 1" }));
    }

    [Test]
    public void EnterAndLeave_PairWhenTheNodeIsDisabledBetween()
    {
        UiInputRig rig = new UiInputRig();
        UiNode node = rig.Box(rig.Page, 0, 0, 50, 50);
        rig.Record(node, "node").LogHover = true;
        rig.Layout();
        rig.Move(10, 10);
        node.Enabled = false;
        rig.Move(100, 100);
        Assert.That(rig.Log, Is.EqualTo(new[] { "node enter", "node leave" }));
    }

    [Test]
    public void ARemovedBehaviour_LeavesItsInteraction()
    {
        UiInputRig rig = new UiInputRig();
        UiNode node = rig.Box(rig.Page, 0, 0, 50, 50);
        UiInputRecorder recorder = rig.Record(node, "node", UiInputRecorder.Join.Track);
        rig.Layout();
        rig.Press(10, 10);
        node.Behaviors.Remove(recorder);
        rig.Release(10, 10);
        Assert.That(rig.Log, Is.EqualTo(new[] { "node press 1", "node end Removed" }));
        Assert.Throws<ArgumentNullException>(() => node.Behaviors.Add(null!));
    }

    [Test]
    public void Detaching_EndsHover_AndARootIsInOneContext()
    {
        UiInputRig rig = new UiInputRig();
        UiNode node = rig.Box(rig.Page, 0, 0, 50, 50);
        rig.Layout();
        rig.Move(10, 10);
        Assert.That(node.IsHovered, Is.True);
        UiInput other = new UiInput();
        Assert.Throws<InvalidOperationException>(() => other.Attach(other.AddSurface(), rig.Root));
        rig.Input.Detach(rig.Surface, rig.Root);
        Assert.That(node.IsHovered, Is.False);
        other.Attach(other.AddSurface(), rig.Root);
    }

    [Test]
    public void LocalPositions_StartAtTheSnappedEdge()
    {
        UiInputRig rig = new UiInputRig(1.25f);
        UiNode node = rig.Box(rig.Page, 10.2f, 0, 10, 10);
        UiInputRecorder recorder = rig.Record(node, "node");
        rig.Layout();
        rig.Press(13, 5);
        Assert.That(recorder.LastPress!.LocalPosition.X, Is.EqualTo(0));
    }
}
