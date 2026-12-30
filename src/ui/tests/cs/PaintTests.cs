using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Buckminster.Rhl;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

// A painter that throws, for the failure tests.
internal sealed record class UiThrowingPainter : Painter
{
    public override void Paint(PaintContext context, Vector2F size)
    {
        throw new InvalidOperationException("UiThrowingPainter always throws");
    }
}

// A painter that boxes one given rect, for the rect validation tests.
internal sealed record class UiRectPainter(Rect2F Rect) : Painter
{
    public override void Paint(PaintContext context, Vector2F size)
    {
        context.Box(Rect, Color.White, 0, 0, Color.White);
    }
}

// Paints one box wider than any node it sits in, with its own paint clipped to the node: a scrolled line of text.
internal class UiClippedContent : UiNode
{
    protected internal override bool ClipsContent
    {
        get
        {
            return true;
        }
    }

    protected override Extent MeasureWidth(MeasureContext context)
    {
        return new Extent(0, 0);
    }

    protected override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        return new ExtentHeight(0, 0, null);
    }

    protected override void Arrange(ArrangeContext context, Vector2F size)
    {
    }

    protected override void Paint(PaintContext context, Vector2F size)
    {
        context.Box(new Rect2F(new Vector2F(-50, 0), new Vector2F(300, size.Y)), Color.Linear(13, 0, 0, 1), 0, 0, default);
    }
}

// Paint: retained per-node draw lists, when they repaint, the paint scope rules, and how draws are gathered (order, clip, snapping, batching). Headless: nothing here needs a device.
[TestFixture]
public class UiPaintTests
{
    private static List<UiBatch> Gather(UiRoot root)
    {
        root.UpdateLayout();
        root.Paint();
        return UiGeometry.Build(root, root.SurfaceSize * root.Scale, new GlyphAtlas());
    }

    private static List<VertexUi> Quads(List<UiBatch> batches)
    {
        List<VertexUi> firsts = new List<VertexUi>();
        foreach (UiBatch batch in batches)
        {
            for (int index = 0; index < batch.Vertices.Count; index += 4)
            {
                firsts.Add(batch.Vertices[index]);
            }
        }
        return firsts;
    }

    // The quad whose fill's red channel is `red`.
    private static VertexUi QuadOf(List<UiBatch> batches, float red)
    {
        return Quads(batches).Single(vertex => vertex.Fill.R == red);
    }

    // A quad's rect in physical pixels: left, top, right, bottom.
    private static Rect2F Edges(VertexUi vertex)
    {
        Vector2F center = vertex.Position - vertex.Local;
        return new Rect2F(center - vertex.HalfSize, center + vertex.HalfSize);
    }

    private static Color Red(float red)
    {
        return Color.Linear(red, 0, 0, 1);
    }

    private static UiPaintProbe Probe(UiNode parent, float width, float height, float shade)
    {
        UiPaintProbe probe = new UiPaintProbe(width, height);
        probe.Shade = shade;
        return UiTest.Add(parent, probe);
    }

    [Test]
    public void PainterAndContent_LandInLocalCoordinates_ContentInsideThePadding()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiPaintProbe node = Probe(column, 50, 20, 0);
        node.Padding = new Thickness(5, 6, 7, 8);
        node.Painter = new PainterBox(Color.White, 0, 0, Color.White);
        Gather(root);
        Assert.That(node.DrawList.Select(command => command.Rect), Is.EqualTo(new[] { UiTest.R(0, 0, 62, 34), UiTest.R(5, 6, 50, 20) }));
        node.Direction = Direction.Rtl;
        Gather(root);
        Assert.That(node.DrawList[1].Rect, Is.EqualTo(UiTest.R(7, 6, 50, 20)), "content paints in physical coordinates, inside the mirrored padding");
    }

    [Test]
    public void Order_PainterContentChildren_ThenPopups_ThenLaterLayers()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiNode first = UiTest.Layer(root, Axis.Vertical);
        UiPaintCounter counter = new UiPaintCounter();
        first.Painter = new UiCountingPainter(counter, Red(1));
        UiPaintProbe x = Probe(first, 10, 10, 2);
        x.Painter = new UiCountingPainter(counter, Red(3));
        UiPaintProbe y = Probe(first, 10, 10, 5);
        y.Painter = new UiCountingPainter(counter, Red(4));
        Layer second = root.AddLayer("second", new UiStack(Axis.Vertical));
        second.Root.Painter = new UiCountingPainter(counter, Red(6));
        UiPaintProbe popup = UiTest.Leaf(root, new UiPaintProbe(10, 10) { Shade = 8 });
        root.Layers[0].Open(popup, x, new Placement(x, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        float[] reds = Quads(Gather(root)).Select(vertex => vertex.Fill.R).ToArray();
        Assert.That(reds, Is.EqualTo(new float[] { 1, 3, 2, 4, 5, 8, 6 }));
    }

    [Test]
    public void Unplaced_SkippedRemovedAndDetached_DontPaint()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiPaintCounter counter = new UiPaintCounter();
        UiProbe skipper = UiTest.Add(column, new UiProbe { PlaceChildren = false, OnArrange = context => context.Children(Slot.Children)[0].Skip() });
        UiNode skipped = UiTest.Add(skipper, new UiBlank());
        skipped.Painter = new UiCountingPainter(counter, Red(1));
        UiBlank detached = new UiBlank();
        detached.Painter = new UiCountingPainter(counter, Red(2));
        UiPaintProbe removed = Probe(column, 10, 10, 3);
        Assert.That(Quads(Gather(root)).Select(vertex => vertex.Fill.R), Does.Contain(3f));
        column.Remove(removed);
        List<UiBatch> batches = Gather(root);
        Assert.That(counter.Paints, Is.Zero);
        Assert.That(Quads(batches).Select(vertex => vertex.Fill.R), Is.Empty);
    }

    [Test]
    public void Repaint_MoveDoesnt_ResizeAndScaleDo()
    {
        UiRoot root = UiTest.Root(200, 100);
        Layer layer = root.AddLayer("main", new UiPin());
        UiPaintCounter counter = new UiPaintCounter();
        UiPaintProbe node = Probe(layer.Root, 40, 20, 0);
        node.Painter = new UiCountingPainter(counter, Red(1));
        node.LayoutParams = new ParamsPin(new[] { new Pin(0, null, 0, 30) }, new[] { new Pin(0, null, 0, 10) });
        Gather(root);
        Assert.That(counter.Paints, Is.EqualTo(1));
        node.LayoutParams = new ParamsPin(new[] { new Pin(0, null, 0, 30.4f) }, new[] { new Pin(0, null, 0, 10) });
        Gather(root);
        node.LayoutParams = new ParamsPin(new[] { new Pin(0, null, 0, 31) }, new[] { new Pin(0, null, 0, 10) });
        Gather(root);
        Assert.That(counter.Paints, Is.EqualTo(1), "moves, sub-pixel included, don't repaint");
        node.Width = SizeSpec.Fixed(50);
        Gather(root);
        Assert.That(counter.Paints, Is.EqualTo(2), "a resize repaints");
        root.Scale = 2;
        Gather(root);
        Assert.That(counter.Paints, Is.EqualTo(3), "a scale change repaints");
    }

    [Test]
    public void Repaint_PaintClassProperty_RepaintsOnlyThatNode_WithoutLayout()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiPaintProbe a = Probe(column, 10, 10, 0);
        UiPaintProbe b = Probe(column, 10, 10, 0);
        Gather(root);
        (int measures, int arranges) = (a.Measures, a.Arranges);
        a.Shade = 1;
        Gather(root);
        Assert.That((a.Paints, b.Paints), Is.EqualTo((2, 1)));
        Assert.That((a.Measures, a.Arranges), Is.EqualTo((measures, arranges)));
    }

    // A kind that only paints, on the engine's blank.
    private sealed class PaintingBlank : UiBlank
    {
        public int Paints { get; private set; }

        protected override void Paint(PaintContext context, Vector2F size)
        {
            Paints++;
        }
    }

    [Test]
    public void AKindOfBlank_Paints()
    {
        UiRoot root = UiTest.Root(200, 100);
        PaintingBlank node = UiTest.Add(UiTest.Layer(root, Axis.Vertical), new PaintingBlank { Width = SizeSpec.Fixed(20), Height = SizeSpec.Fixed(20) });
        Gather(root);
        Assert.That(node.Paints, Is.EqualTo(1));
    }

    [Test]
    public void Frame_InWhichNothingChanged_AllocatesNothing()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        for (int row = 0; row < 20; row++)
        {
            UiStack line = UiTest.Add(column, new UiStack(Axis.Horizontal) { StyleSlot = StyleSlot.Panel });
            line.Add(new UiCheckBox());
            line.Add(new UiBlank());
        }
        root.AddLayer("popups", new UiBlank()).Open(new UiBlank(), column, new Placement(column, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        for (int warm = 0; warm < 3; warm++)
        {
            root.Update();
            root.Paint();
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        root.Update();
        root.Paint();
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }

    [Test]
    public void Repaint_PaddingAndAncestorDirection_RepaintTheContent()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiStack group = UiTest.Add(column, new UiStack(Axis.Vertical));
        UiPaintProbe node = Probe(group, 10, 10, 0);
        Gather(root);
        node.Padding = new Thickness(1, 2, 3, 4);
        Gather(root);
        Assert.That(node.DrawList.Single().Rect.Min, Is.EqualTo(new Vector2F(1, 2)));
        group.Direction = Direction.Rtl;
        Gather(root);
        Assert.That(node.DrawList.Single().Rect.Min, Is.EqualTo(new Vector2F(3, 2)), "an ancestor's direction mirrors the padding the content paints inside");
    }

    // The node keeps its size throughout (it is fixed), so only the failure itself can say its content must change.
    [Test]
    public void Repaint_ALayoutThatFailsOrRecoversAtTheSameSize_RepaintsItsContent()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(200, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiPaintProbe probe = new UiPaintProbe(10, 10);
        UiNode node = UiTest.Add(column, probe);
        node.Width = SizeSpec.Fixed(10);
        node.Height = SizeSpec.Fixed(10);
        Gather(root);
        Assert.That(node.DrawList, Has.Count.EqualTo(1));
        probe.ThrowInArrange = true;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"{node} failed arranging"));
        UiTest.Add(node, new UiBlank());
        Gather(root);
        Assert.That(node.DrawList, Is.Empty, "a failed layout's content isn't drawn");
        probe.ThrowInArrange = false;
        UiTest.Add(node, new UiBlank());
        Gather(root);
        Assert.That(node.DrawList, Has.Count.EqualTo(1), "recovering through a child change repaints the content");
    }

    [Test]
    public void Repaint_EqualPainter_RepaintsNothing()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiPaintCounter counter = new UiPaintCounter();
        UiPaintProbe node = Probe(column, 10, 10, 0);
        node.Painter = new UiCountingPainter(counter, Red(1));
        Gather(root);
        node.Painter = new UiCountingPainter(counter, Red(1));
        Gather(root);
        Assert.That(counter.Paints, Is.EqualTo(1));
        node.Painter = new UiCountingPainter(counter, Red(2));
        Gather(root);
        Assert.That(counter.Paints, Is.EqualTo(2));
    }

    [Test]
    public void Repaint_PaintClassInheritedProperty_RepaintsExactlyItsInheritors()
    {
        InheritedProperty<float> shade = new InheritedProperty<float>("UiTestShade", 0, Invalidation.Paint);
        UiRoot root = UiTest.Root(200, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiStack group = UiTest.Add(column, new UiStack(Axis.Vertical));
        UiPaintProbe inheriting = Probe(group, 10, 10, 0);
        UiPaintProbe own = Probe(group, 10, 10, 0);
        own.SetInherited(shade, 5);
        UiPaintProbe outside = Probe(column, 10, 10, 0);
        Gather(root);
        int measures = inheriting.Measures;
        group.SetInherited(shade, 1);
        Gather(root);
        Assert.That(inheriting.Paints, Is.EqualTo(2));
        Assert.That(own.Paints, Is.EqualTo(1));
        Assert.That(outside.Paints, Is.EqualTo(1));
        Assert.That(inheriting.Measures, Is.EqualTo(measures));
    }

    [Test]
    public void Scope_PaintThatChangesAProperty_IsRefusedAndIsolated()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(200, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiPaintProbe mutating = Probe(column, 10, 10, 0);
        mutating.OnPaint = context => context.Node.Padding = new Thickness(1, 1, 1, 1);
        UiPaintProbe sibling = Probe(column, 10, 10, 0);
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"{mutating} failed to paint") && record.Message.Contains("paint must not change anything"));
        Gather(root);
        Assert.That(mutating.Padding, Is.Null);
        Assert.That(mutating.DrawList, Is.Empty);
        Assert.That(sibling.DrawList, Has.Count.EqualTo(1));
    }

    [Test]
    public void Scope_ThrowingPainter_IsReportedOnceUntilInvalidated_AndChildrenStillPaint()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(200, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiStack failing = UiTest.Add(column, new UiStack(Axis.Vertical));
        failing.Painter = new UiThrowingPainter();
        UiPaintProbe child = Probe(failing, 10, 10, 0);
        UiPaintProbe sibling = Probe(column, 10, 10, 0);
        UiPaintProbe content = new UiPaintProbe(10, 10);
        content.OnPaint = context => throw new InvalidOperationException("probe throws");
        UiNode throwingContent = UiTest.Add(column, content);
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"{failing} failed to paint"));
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"{throwingContent} failed to paint"));
        Gather(root);
        Gather(root);
        Assert.That(content.Paints, Is.EqualTo(1), "a failed node isn't retried, so it isn't reported again, until it is invalidated");
        Assert.That(failing.DrawList, Is.Empty);
        Assert.That(child.DrawList, Has.Count.EqualTo(1));
        Assert.That(sibling.DrawList, Has.Count.EqualTo(1));
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"{throwingContent} failed to paint"));
        content.Shade = 1;
        Gather(root);
        Assert.That(content.Paints, Is.EqualTo(2), "an invalidated node is retried, and reported again");
    }

    [Test]
    public void Paint_FromInsideALayoutOrAPaint_IsRefused()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        bool refusedInArrange = false;
        bool refusedInPaint = false;
        UiTest.Add(column, new UiProbe
        {
            OnArrange = context =>
            {
                try
                {
                    root.Paint();
                }
                catch (InvalidOperationException)
                {
                    refusedInArrange = true;
                }
            },
        });
        UiPaintProbe painting = Probe(column, 10, 10, 0);
        painting.OnPaint = context =>
        {
            try
            {
                context.Node.Root!.Paint();
            }
            catch (InvalidOperationException)
            {
                refusedInPaint = true;
            }
        };
        Gather(root);
        Assert.That((refusedInArrange, refusedInPaint), Is.EqualTo((true, true)));
    }

    [Test]
    public void Clip_NestedClipsIntersect_InOneBatch()
    {
        UiRoot root = UiTest.Root(200, 200);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiStack outer = UiTest.Add(column, new UiStack(Axis.Vertical));
        outer.Width = SizeSpec.Fixed(100);
        outer.Height = SizeSpec.Fixed(50);
        outer.ClipChildren = true;
        UiStack inner = UiTest.Add(outer, new UiStack(Axis.Vertical));
        inner.Width = SizeSpec.Fixed(60);
        inner.Height = SizeSpec.Fixed(80);
        inner.ClipChildren = true;
        Probe(inner, 200, 200, 7);
        Probe(column, 10, 10, 9);
        outer.Painter = new PainterBox(Red(11), 0, 0, Red(11));
        List<UiBatch> batches = Gather(root);
        Assert.That(QuadOf(batches, 7).Clip, Is.EqualTo(new Rect2F(new Vector2F(0, 0), new Vector2F(60, 50))));
        Assert.That(QuadOf(batches, 11).Clip, Is.EqualTo(new Rect2F(new Vector2F(0, 0), new Vector2F(200, 200))), "a node's clip applies to its descendants, not its own paint");
        Assert.That(QuadOf(batches, 9).Clip, Is.EqualTo(new Rect2F(new Vector2F(0, 0), new Vector2F(200, 200))), "a sibling after the clipped subtree is clipped only by the target");
        Assert.That(batches, Has.Count.EqualTo(1), "clip changes don't break a batch");
    }

    [Test]
    public void Clip_ALayoutThatClipsItsContent_ClipsItsOwnPaint()
    {
        UiRoot root = UiTest.Root(200, 200);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiClippedContent field = UiTest.Add(column, new UiClippedContent());
        field.Width = SizeSpec.Fixed(60);
        field.Height = SizeSpec.Fixed(20);
        Assert.That(QuadOf(Gather(root), 13).Clip, Is.EqualTo(new Rect2F(new Vector2F(0, 0), new Vector2F(60, 20))));
    }

    [Test]
    public void Clip_ScrollClipsItsContent()
    {
        UiRoot root = UiTest.Root(200, 200);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiScroll scroll = UiTest.Add(column, new UiScroll());
        scroll.Width = SizeSpec.Fixed(50);
        scroll.Height = SizeSpec.Fixed(30);
        Probe(scroll, 40, 100, 7);
        Assert.That(QuadOf(Gather(root), 7).Clip, Is.EqualTo(new Rect2F(new Vector2F(0, 0), new Vector2F(50, 30))));
    }

    [Test]
    public void Clip_WhollyClippedCommandsAndSubtrees_EmitNothing()
    {
        UiRoot root = UiTest.Root(200, 200);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiStack box = UiTest.Add(column, new UiStack(Axis.Vertical));
        box.Width = SizeSpec.Fixed(20);
        box.Height = SizeSpec.Fixed(20);
        box.ClipChildren = true;
        Probe(box, 20, 30, 1);
        Probe(box, 20, 10, 2);
        UiStack empty = UiTest.Add(column, new UiStack(Axis.Vertical));
        empty.Height = SizeSpec.Fixed(0);
        empty.ClipChildren = true;
        Probe(empty, 10, 10, 3);
        float[] reds = Quads(Gather(root)).Select(vertex => vertex.Fill.R).ToArray();
        Assert.That(reds, Does.Contain(1f));
        Assert.That(reds, Does.Not.Contain(2f), "a command wholly outside its clip is culled");
        Assert.That(reds, Does.Not.Contain(3f), "children of an empty clip are skipped");
    }

    [Test]
    public void Clip_ARootDrawsOnlyInsideItsOwnRect_InATargetBiggerThanIt()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        Probe(column, 150, 150, 7);
        root.UpdateLayout();
        root.Paint();
        List<UiBatch> batches = UiGeometry.Build(root, new Vector2F(300, 300), new GlyphAtlas());
        Assert.That(QuadOf(batches, 7).Clip, Is.EqualTo(new Rect2F(new Vector2F(0, 0), new Vector2F(100, 100))));
    }

    [Test]
    public void Origin_MovesTheRootsDrawing_AndItsClip()
    {
        UiRoot root = UiTest.Root(100, 100);
        root.Origin = new Vector2I(50, 30);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        Probe(column, 150, 150, 7);
        root.UpdateLayout();
        root.Paint();
        VertexUi quad = QuadOf(UiGeometry.Build(root, new Vector2F(300, 300), new GlyphAtlas()), 7);
        Assert.That(Edges(quad).Min, Is.EqualTo(new Vector2F(50, 30)));
        Assert.That(quad.Clip, Is.EqualTo(new Rect2F(new Vector2F(50, 30), new Vector2F(150, 130))));
    }

    [Test]
    public void Clip_APopupOpenedFromInsideAScroll_IsNotClipped()
    {
        UiRoot root = UiTest.Root(200, 200);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiScroll scroll = UiTest.Add(column, new UiScroll());
        scroll.Width = SizeSpec.Fixed(50);
        scroll.Height = SizeSpec.Fixed(30);
        UiPaintProbe button = Probe(scroll, 40, 20, 1);
        Layer popups = root.AddLayer("popups", new UiBlank());
        popups.Open(UiTest.Leaf(root, new UiPaintProbe(80, 80) { Shade = 2 }), button, new Placement(button, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        Assert.That(QuadOf(Gather(root), 2).Clip, Is.EqualTo(new Rect2F(new Vector2F(0, 0), new Vector2F(200, 200))));
    }

    [Test]
    public void Snapping_AtAFractionalScale_BoxesLandOnPixelEdges_AndSiblingsShareThem()
    {
        UiRoot root = new UiRoot(new Vector2F(100, 20), 1.25f, null, new Theme());
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        Probe(row, 10.3f, 10, 1);
        Probe(row, 10.3f, 10, 2);
        List<UiBatch> batches = Gather(root);
        Rect2F first = Edges(QuadOf(batches, 1));
        Rect2F second = Edges(QuadOf(batches, 2));
        Assert.That(first, Is.EqualTo(new Rect2F(new Vector2F(0, 0), new Vector2F(13, 13))));
        Assert.That(second, Is.EqualTo(new Rect2F(new Vector2F(13, 0), new Vector2F(26, 13))));
    }

    [Test]
    public void Values_ColoursReachTheVerticesPremultipliedAndUnclamped()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode node = UiTest.Add(column, new UiBlank());
        node.Width = SizeSpec.Fixed(10);
        node.Height = SizeSpec.Fixed(10);
        node.Painter = new PainterBox(Color.Linear(4, -0.5f, 1, 0.5f), 0, 0, Color.Linear(1, 1, 1, 0.25f));
        VertexUi vertex = Quads(Gather(root)).Single();
        Assert.That(vertex.Fill, Is.EqualTo(Color.Linear(2, -0.25f, 0.5f, 0.5f)));
        Assert.That(vertex.Border, Is.EqualTo(Color.Linear(0.25f, 0.25f, 0.25f, 0.25f)));
    }

    // Whole-pixel corners are what keeps a rasterizer's own vertex grid from moving what the quad shows (UiGeometry.Emit).
    [Test]
    public void Quads_HaveWholePixelCorners_APixelOrMorePastTheirRect()
    {
        Rect2F rect = new Rect2F(new Vector2F(5.03f, 7.5f), new Vector2F(11, 12.97f));
        UiRoot root = UiTest.Root(100, 100);
        UiNode node = UiTest.Add(UiTest.Layer(root, Axis.Vertical), new UiBlank());
        node.Width = SizeSpec.Fixed(50);
        node.Height = SizeSpec.Fixed(50);
        node.Painter = new UiRectPainter(rect);
        List<VertexUi> vertices = Gather(root).Single().Vertices;
        Assert.That(vertices.Select(vertex => vertex.Position), Is.EqualTo(new[] { new Vector2F(4, 6), new Vector2F(12, 6), new Vector2F(4, 14), new Vector2F(12, 14) }));
        foreach (VertexUi vertex in vertices)
        {
            Rect2F edges = Edges(vertex);
            Assert.That((edges.Min - rect.Min).Length, Is.LessThan(1e-5f), "each corner still says where the rect itself is");
            Assert.That((edges.Max - rect.Max).Length, Is.LessThan(1e-5f));
        }
    }

    [Test]
    public void Values_AnInvertedPaintRectFailsThePaint_AndAnEmptyOneIsAccepted()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(100, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode inverted = UiTest.Add(column, new UiBlank());
        inverted.Width = SizeSpec.Fixed(10);
        inverted.Height = SizeSpec.Fixed(10);
        inverted.Painter = new UiRectPainter(new Rect2F(new Vector2F(5, 0), new Vector2F(4, 10)));
        UiNode empty = UiTest.Add(column, new UiBlank());
        empty.Width = SizeSpec.Fixed(10);
        empty.Height = SizeSpec.Fixed(10);
        empty.Painter = new UiRectPainter(new Rect2F(new Vector2F(5, 5), new Vector2F(5, 5)));
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"{inverted} failed to paint") && record.Message.Contains(nameof(ArgumentOutOfRangeException)));
        Gather(root);
        Assert.That(inverted.DrawList, Is.Empty);
        Assert.That(empty.DrawList, Has.Count.EqualTo(1), "an empty rect is valid; drawing culls it");
    }

    // The layout is hand-written against the struct, whose Clip field's order comes from General's Rust Rect2F.
    [Test]
    public void Vertex_LayoutMatchesTheStruct()
    {
        VertexLayout layout = VertexUi.CreateLayout();
        string[] fields = typeof(VertexUi).GetFields().Select(field => field.Name).ToArray();
        Assert.That(layout.Stride, Is.EqualTo(Marshal.SizeOf<VertexUi>()));
        Assert.That(layout.Elements.Select(element => (int)element.Offset), Is.EqualTo(fields.Select(field => (int)Marshal.OffsetOf<VertexUi>(field))));
        Assert.That(Marshal.OffsetOf<Rect2F>(nameof(Rect2F.Max)), Is.EqualTo((nint)8), "Clip reads as (min.x, min.y, max.x, max.y)");
    }

    [Test]
    public void Values_PainterBoxRefusesNonFiniteOrNegativeLengths()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PainterBox(Color.White, float.NaN, 0, Color.White));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PainterBox(Color.White, -1, 0, Color.White));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PainterBox(Color.White, 0, -1, Color.White));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PainterBox(Color.White, 0, float.PositiveInfinity, Color.White));
    }
}
