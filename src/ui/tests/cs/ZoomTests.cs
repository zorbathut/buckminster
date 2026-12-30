using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;
using Buckminster.Text;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

// UiNode.Zoom: a node and its subtree in units zoom times the parent's, CSS zoom's semantics. Its position is in the parent's units and its size in its own; AbsoluteRect is in the root's units; drawing, hits, the caret and popups follow the effective scale.
[TestFixture]
public class UiZoomTests : UiInputFixture
{
    private static UiNode Fixed(UiNode parent, float width, float height)
    {
        UiNode node = UiTest.Add(parent, new LayoutStack(Axis.Vertical));
        node.Width = SizeSpec.Fixed(width);
        node.Height = SizeSpec.Fixed(height);
        return node;
    }

    [Test]
    public void Zoom_ScalesTheNodesOuterSize_WhileItsChildrenLayOutInItsOwnUnits()
    {
        UiRoot root = UiTest.Root(400, 400);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        Fixed(column, 10, 10);
        UiNode panel = Fixed(column, 50, 20);
        panel.Padding = new Thickness(5, 5, 5, 5);
        panel.Zoom = 2;
        UiNode child = Fixed(panel, 30, 10);
        List<SizeChange> sizes = new List<SizeChange>();
        panel.SizeChanged = change => sizes.Add(change);
        root.Update();
        Assert.That(panel.Bounds, Is.EqualTo(UiTest.R(0, 10, 100, 40)), "position in the parent's units, size outer");
        Assert.That(child.Bounds, Is.EqualTo(UiTest.R(5, 5, 30, 10)), "the child places in the panel's own units");
        Assert.That(child.AbsoluteRect, Is.EqualTo(UiTest.R(10, 20, 60, 20)), "and lands in the root's units");
        Assert.That(sizes.Single().Current, Is.EqualTo(new Vector2F(50, 20)), "a size observer hears its own units");
        Assert.That(child.EffectiveScale, Is.EqualTo(2f));
    }

    [Test]
    public void Zoom_ScalesTheBaselineItReports()
    {
        UiRoot root = UiTest.Root(400, 400);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode text = UiTest.Add(column, new UiMonoText("ab"));
        text.Zoom = 2;
        Assert.That(text.MeasureHeightOuter(40).Baseline, Is.EqualTo(32f));
    }

    [Test]
    public void NestedZooms_Multiply()
    {
        UiRoot root = UiTest.Root(400, 400);
        root.Scale = 1.5f;
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode outer = Fixed(column, 100, 100);
        outer.Zoom = 2;
        UiNode inner = Fixed(outer, 50, 50);
        inner.Zoom = 0.5f;
        UiNode leaf = Fixed(inner, 10, 10);
        root.UpdateLayout();
        Assert.That(leaf.AbsoluteRect, Is.EqualTo(UiTest.R(0, 0, 10, 10)));
        Assert.That(leaf.EffectiveScale, Is.EqualTo(1.5f));
    }

    [Test]
    public void Siblings_InsideAFractionalZoom_ShareTheirSnappedEdges()
    {
        UiRoot root = UiTest.Root(400, 400);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode row = UiTest.Add(column, new LayoutStack(Axis.Horizontal));
        row.Zoom = 1.5f;
        UiNode first = Fixed(row, 7, 7);
        UiNode second = Fixed(row, 7, 7);
        root.UpdateLayout();
        Assert.That(first.PhysicalEdges().Max.X, Is.EqualTo(second.PhysicalEdges().Min.X));
    }

    [Test]
    public void FitWidthText_DoesntWrap_UnderAnyZoom()
    {
        using FontLibrary fonts = new FontLibrary();
        foreach (float zoom in Enumerable.Range(0, 400).Select(i => 0.05f + i * 0.0123f))
        {
            UiRoot root = new UiRoot(new Vector2F(4000, 400), 1, fonts, new Theme());
            UiNode column = UiTest.Layer(root, Axis.Vertical);
            UiNode row = UiTest.Add(column, new LayoutStack(Axis.Horizontal));
            UiNode text = UiTest.Add(row, new LayoutText("Several words of text") { Families = [fonts.Default] });
            root.UpdateLayout();
            float oneLine = text.Bounds.Size.Y;
            text.Zoom = zoom;
            root.UpdateLayout();
            Assert.That(text.Bounds.Size.Y, Is.EqualTo(oneLine * zoom).Within(1e-3f), $"one line at zoom {zoom}");
        }
    }

    [Test]
    public void RightToLeft_PlacesAZoomedChildByItsOuterWidth()
    {
        UiRoot root = UiTest.Root(400, 400);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode row = UiTest.Add(column, new LayoutStack(Axis.Horizontal));
        row.Width = SizeSpec.Fixed(200);
        row.Direction = Direction.Rtl;
        UiNode child = Fixed(row, 20, 10);
        child.Zoom = 2;
        root.UpdateLayout();
        Assert.That(child.Bounds, Is.EqualTo(UiTest.R(160, 0, 40, 20)));
    }

    [Test]
    public void Drawing_FollowsTheEffectiveScale()
    {
        UiRoot root = UiTest.Root(400, 400);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode box = Fixed(column, 20, 10);
        box.Zoom = 2;
        box.Painter = new PainterBox(Color.Linear(5, 0, 0, 1), 3, 1, Color.White);
        root.UpdateLayout();
        root.Paint();
        VertexUi first = UiGeometry.Build(root, root.SurfaceSize, new GlyphAtlas()).Single().Vertices[0];
        Assert.That(first.Shape.X, Is.EqualTo(6f), "corner radius");
        Assert.That(first.Shape.Y, Is.EqualTo(2f), "border width");
        Assert.That(first.HalfSize, Is.EqualTo(new Vector2F(20, 10)), "the quad covers the outer size");
    }

    [Test]
    public void Zoom_ChangingIt_RepaintsTheSubtreeAtTheNewScale()
    {
        UiRoot root = UiTest.Root(400, 400);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode panel = Fixed(column, 20, 20);
        UiPaintProbe probe = new UiPaintProbe(5, 5);
        UiTest.Add(panel, probe);
        root.UpdateLayout();
        root.Paint();
        int painted = probe.Paints;
        panel.Zoom = 3;
        root.UpdateLayout();
        root.Paint();
        Assert.That(probe.Paints, Is.EqualTo(painted + 1));
    }

    [Test]
    public void HitTesting_LandsOnAndInsideAZoomedNode_WithLocalPositionsInItsOwnUnits()
    {
        UiInputRig rig = new UiInputRig();
        UiNode zoomed = rig.Box(rig.Page, 20, 20, 100, 100);
        zoomed.Zoom = 2;
        UiNode inner = rig.Box(zoomed, 10, 10, 10, 10);
        UiNode clipped = rig.Box(zoomed, 45, 45, 20, 20);
        zoomed.ClipChildren = true;
        rig.Layout();
        Assert.That(inner.AbsoluteRect, Is.EqualTo(UiTest.R(40, 40, 20, 20)));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(50, 50)).Target, Is.SameAs(inner));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(70, 70)).Target, Is.SameAs(zoomed));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(115, 115)).Target, Is.SameAs(clipped));
        Assert.That(rig.Input.HitTest(rig.Surface, new Vector2F(125, 125)).Result, Is.EqualTo(InputResult.Unused), "clipped to the zoomed node's outer rect");
        Assert.That(UiInput.Local(inner, new Vector2F(50, 50)), Is.EqualTo(new Vector2F(5, 5)));
    }

    [Test]
    public void GestureSlop_StaysInTheRootsUnits()
    {
        UiInputRig rig = new UiInputRig();
        UiNode zoomed = rig.Box(rig.Page, 0, 0, 100, 100);
        zoomed.Zoom = 0.5f;
        rig.Layout();
        Assert.That(zoomed.OwnLength(8), Is.EqualTo(16f));
    }

    [Test]
    public void Reveal_ScrollsAZoomedChildIntoView()
    {
        UiRoot root = UiTest.Root(200, 200);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        LayoutScroll scrolling = new LayoutScroll();
        UiNode scroll = UiTest.Add(column, scrolling);
        scroll.Width = SizeSpec.Fixed(100);
        scroll.Height = SizeSpec.Fixed(100);
        UiNode content = UiTest.Add(scroll, new LayoutStack(Axis.Vertical));
        content.Zoom = 2;
        UiNode last = null!;
        for (int i = 0; i < 4; i++)
        {
            last = Fixed(content, 10, 50);
        }
        root.UpdateLayout();
        UiInput.Reveal(last, new Rect2F(Vector2F.Zero, new Vector2F(10, 50)));
        root.UpdateLayout();
        Assert.That(scrolling.AppliedOffset, Is.EqualTo(300f), "the last child, 300 to 400 in the viewport's units, brought to its bottom");
    }

    [Test]
    public void APopup_TakesItsTargetsZoom_AndFollowsARetarget()
    {
        UiRoot root = UiTest.Root(400, 400);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode panel = Fixed(column, 100, 50);
        panel.Zoom = 2;
        UiNode button = Fixed(panel, 30, 10);
        UiNode plain = Fixed(column, 30, 10);
        Layer popups = root.AddLayer("popups", new UiNode());
        UiNode content = UiTest.Leaf(root, new UiPaintProbe(20, 10));
        Popup popup = popups.Open(content, button, new Placement(button, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        root.UpdateLayout();
        Assert.That(content.AbsoluteRect, Is.EqualTo(UiTest.R(0, 20, 40, 20)), "below the button, at its zoom");
        Assert.That(content.EffectiveScale, Is.EqualTo(2f));
        popup.Placement = new Placement(plain, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false);
        root.UpdateLayout();
        Assert.That(content.AbsoluteRect, Is.EqualTo(UiTest.R(0, 110, 20, 10)));
    }

    [Test]
    public void APopupWhoseTargetMovesUnderItsOwnContent_IsHidden_NotLooped()
    {
        UiRoot root = UiTest.Root(400, 400);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode target = Fixed(column, 30, 10);
        target.Zoom = 2;
        Layer popups = root.AddLayer("popups", new UiNode());
        UiNode content = UiTest.Leaf(root, new LayoutStack(Axis.Vertical));
        popups.Open(content, column, new Placement(target, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        root.Update();
        Assert.That(content.EffectiveScale, Is.EqualTo(2f));
        column.Remove(target);
        content.Add(target);
        // Its target is now inside its own hidden content, so unplaced: an expected race, quietly hidden.
        root.Update();
        Assert.That(content.IsPlaced, Is.False);
        Assert.That(target.EffectiveScale, Is.EqualTo(4f), "the content keeps the zoom it was last placed at");
    }

    [Test]
    public void AssistiveTechsBounds_AreInSurfacePixels_PastTheOriginAndThroughTheZoom()
    {
        UiInputRig rig = new UiInputRig(scale: 1.5f);
        rig.Root.Origin = new Vector2I(40, 30);
        UiNode zoomed = rig.Box(rig.Page, 10, 10, 100, 60, HitMode.Children);
        zoomed.Zoom = 2;
        UiNode button = rig.Box(zoomed, 5, 5, 20, 10);
        button.Semantics = new Semantics { Role = SemanticRole.Button, Label = "OK" };
        rig.Layout();
        rig.Input.Update(1);
        SemanticNode node = rig.Input.SemanticsOf(rig.Surface).Get(SemanticRole.Button, "OK");
        // (10 + 5 x 2) x 1.5 + 40 across, (10 + 5 x 2) x 1.5 + 30 down, 20 x 2 x 1.5 by 10 x 2 x 1.5.
        Assert.That(node.Bounds, Is.EqualTo(Rect2F.FromMinSize(new Vector2F(70, 60), new Vector2F(60, 30))));
    }

    [Test]
    public void APopupsContent_CanCarryAZoomOfItsOwn()
    {
        UiRoot root = UiTest.Root(400, 400);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode button = Fixed(column, 30, 10);
        Layer popups = root.AddLayer("popups", new UiNode());
        UiNode content = UiTest.Leaf(root, new UiPaintProbe(20, 10));
        content.Zoom = 3;
        popups.Open(content, button, new Placement(button, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        root.UpdateLayout();
        Assert.That(content.AbsoluteRect, Is.EqualTo(UiTest.R(0, 10, 60, 30)));
    }

    [Test]
    public void Zoom_IsRefusedOnALayersRoot_AndMustBeFinitePositive()
    {
        UiRoot root = UiTest.Root(400, 400);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        Assert.Throws<InvalidOperationException>(() => column.Zoom = 2);
        UiNode node = UiTest.Add(column, null);
        foreach (float bad in new[] { 0f, -1f, float.NaN, float.PositiveInfinity })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => node.Zoom = bad);
        }
    }
}
