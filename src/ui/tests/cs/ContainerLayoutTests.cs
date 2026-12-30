using System;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiGridTests
{
    [Test]
    public void Tracks_FitFixedAndGrow()
    {
        UiRoot root = UiTest.Root(200, 100);
        Layer layer = root.AddLayer("main");
        layer.Root.Layout = new LayoutGrid(new[] { SizeSpec.Fit, SizeSpec.Fixed(30), SizeSpec.Grow(1) });
        UiNode a = UiTest.Add(layer.Root, new UiBox(10, 40, 0, 10));
        a.LayoutParams = new ParamsGrid(0, 0);
        UiNode b = UiTest.Add(layer.Root, new UiBox(0, 100, 0, 10));
        b.LayoutParams = new ParamsGrid(0, 1);
        UiNode c = UiTest.Add(layer.Root, new UiBox(0, 20, 0, 10));
        c.LayoutParams = new ParamsGrid(0, 2);
        root.UpdateLayout();
        // Columns 40, 30 and 130: the fixed column ignores its content, and the growing one takes the spare space.
        Assert.That(a.Bounds, Is.EqualTo(UiTest.R(0, 0, 40, 10)));
        Assert.That(b.Bounds, Is.EqualTo(UiTest.R(40, 0, 30, 10)));
        Assert.That(c.Bounds, Is.EqualTo(UiTest.R(70, 0, 20, 10)));
    }

    [Test]
    [RequiresCoreClr]
    public void Tracks_EqualOnesAllocateNothing()
    {
        LayoutGrid layout = new LayoutGrid(new[] { SizeSpec.Fit, SizeSpec.Fixed(30) });
        SizeSpec[] same = [SizeSpec.Fit, SizeSpec.Fixed(30)];
        layout.Columns = same;
        long before = GC.GetAllocatedBytesForCurrentThread();
        layout.Columns = same;
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }

    [Test]
    public void Tracks_NullIsRefused()
    {
        LayoutGrid layout = new LayoutGrid(new[] { SizeSpec.Fit });
        Assert.Throws<ArgumentNullException>(() => layout.Columns = null!);
        Assert.Throws<ArgumentNullException>(() => layout.Rows = null!);
    }

    [Test]
    public void Span_SpreadsItsExcessOverItsColumns()
    {
        UiRoot root = UiTest.Root(300, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        LayoutGrid layout = new LayoutGrid(new[] { SizeSpec.Fit, SizeSpec.Fit });
        layout.ColumnGap = 10;
        UiNode grid = UiTest.Add(page, layout);
        UiNode a = UiTest.Add(grid, new UiBox(20, 20, 0, 10));
        a.LayoutParams = new ParamsGrid(0, 0);
        UiNode b = UiTest.Add(grid, new UiBox(20, 20, 0, 10));
        b.LayoutParams = new ParamsGrid(0, 1);
        UiNode wide = UiTest.Add(grid, new UiBox(100, 100, 0, 10));
        wide.LayoutParams = new ParamsGrid(1, 0, columnSpan: 2);
        root.UpdateLayout();
        // The span needs 100 against 20 + 10 + 20: the other 50 splits evenly, so both columns become 45.
        Assert.That(grid.Bounds.Size.X, Is.EqualTo(100));
        Assert.That(b.Bounds.Min.X, Is.EqualTo(55));
        Assert.That(wide.Bounds, Is.EqualTo(UiTest.R(0, 10, 100, 10)));
    }

    [Test]
    public void Rows_AreMeasuredAtTheSpannedWidth()
    {
        UiRoot root = UiTest.Root(300, 300);
        Layer layer = root.AddLayer("main");
        layer.Root.Layout = new LayoutGrid(new[] { SizeSpec.Fixed(50), SizeSpec.Fixed(50) });
        UiNode text = UiTest.Add(layer.Root, new UiMonoText("aaaa bbbb cccc"));
        text.LayoutParams = new ParamsGrid(0, 0, columnSpan: 2);
        UiNode below = UiTest.Add(layer.Root, new UiBox(0, 10, 0, 10));
        below.LayoutParams = new ParamsGrid(1, 0);
        root.UpdateLayout();
        // 100 wide across both columns, the text wraps to two lines.
        Assert.That(text.Bounds.Size, Is.EqualTo(new Vector2F(100, 40)));
        Assert.That(below.Bounds.Min.Y, Is.EqualTo(40));
    }

    [Test]
    public void CellOutsideTheColumns_FailsTheGrid()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(300, 300);
        Layer layer = root.AddLayer("main");
        layer.Root.Layout = new LayoutGrid(new[] { SizeSpec.Fit });
        UiNode node = UiTest.Add(layer.Root, new UiBox(0, 10, 0, 10));
        node.LayoutParams = new ParamsGrid(0, 1);
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("spans columns 1..1, but the grid has 1"));
        root.UpdateLayout();
        Assert.That(node.IsPlaced, Is.False);
    }
}

[TestFixture]
public class UiFlowTests
{
    [Test]
    public void Wraps_AndItsHeightIsExact()
    {
        UiRoot root = UiTest.Root(100, 300);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        LayoutFlow layout = new LayoutFlow();
        layout.Gap = 10;
        layout.LineGap = 5;
        UiNode flow = UiTest.Add(page, layout);
        flow.Width = SizeSpec.Grow(1);
        UiNode[] items = new UiNode[4];
        for (int i = 0; i < items.Length; i++)
        {
            items[i] = UiTest.Add(flow, new UiBox(0, 40, 0, 10));
        }
        root.UpdateLayout();
        Assert.That(flow.Bounds.Size, Is.EqualTo(new Vector2F(100, 25)));
        Assert.That(items[1].Bounds.Min, Is.EqualTo(new Vector2F(50, 0)));
        Assert.That(items[2].Bounds.Min, Is.EqualTo(new Vector2F(0, 15)));
    }

    [Test]
    public void WideItem_IsCappedAtTheLineWidth()
    {
        UiRoot root = UiTest.Root(100, 300);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiNode flow = UiTest.Add(page, new LayoutFlow());
        flow.Width = SizeSpec.Grow(1);
        UiNode text = UiTest.Add(flow, new UiMonoText("aaaa bbbb cccc"));
        root.UpdateLayout();
        Assert.That(text.Bounds.Size, Is.EqualTo(new Vector2F(100, 40)));
        Assert.That(flow.Bounds.Size.Y, Is.EqualTo(40));
    }
}

[TestFixture]
public class UiScrollTests
{
    private static (UiRoot Root, UiNode Scroll, LayoutScroll Layout) Setup(float height)
    {
        UiRoot root = UiTest.Root(300, 300);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        LayoutScroll layout = new LayoutScroll();
        layout.BarThickness = 15;
        UiNode scroll = UiTest.Add(page, layout);
        scroll.Width = SizeSpec.Fixed(100);
        scroll.Height = SizeSpec.Fixed(height);
        return (root, scroll, layout);
    }

    [Test]
    public void ContentThatFits_GetsNoBar()
    {
        (UiRoot root, UiNode scroll, LayoutScroll layout) = Setup(40);
        UiNode text = UiTest.Add(scroll, new UiMonoText("aaaa bbbb cccc"));
        root.UpdateLayout();
        // Two lines at the full 100: it fits, so no bar, even though it would need three at the narrower width.
        Assert.That(layout.BarShown, Is.False);
        Assert.That(text.Bounds.Size, Is.EqualTo(new Vector2F(100, 40)));
    }

    [Test]
    public void OverflowingContent_ReservesTheBarAndRewraps()
    {
        (UiRoot root, UiNode scroll, LayoutScroll layout) = Setup(30);
        UiNode text = UiTest.Add(scroll, new UiMonoText("aaaa bbbb cccc"));
        root.UpdateLayout();
        // Two lines at 100 overflow 30, so the bar takes 15 and the text rewraps to three lines at 85.
        Assert.That(layout.BarShown, Is.True);
        Assert.That(layout.ContentHeight, Is.EqualTo(60));
        Assert.That(text.Bounds, Is.EqualTo(UiTest.R(0, 0, 85, 60)));
    }

    [Test]
    public void Offset_MovesContentWithinTheScrollableRange()
    {
        (UiRoot root, UiNode scroll, LayoutScroll layout) = Setup(30);
        UiNode text = UiTest.Add(scroll, new UiMonoText("aaaa bbbb cccc"));
        layout.Offset.Value = 10;
        root.UpdateLayout();
        Assert.That(text.Bounds.Min.Y, Is.EqualTo(-10));
        layout.Offset.Value = 1000;
        root.UpdateLayout();
        Assert.That(text.Bounds.Min.Y, Is.EqualTo(-30));
    }
}

[TestFixture]
public class UiFitSlackTests
{
    // 74.6 + 9.7 + 89.7 rounds to 174.0 in float32, while the measured natural width (74.6 + 89.7, then + 9.7) is 173.99998.
    [Test]
    public void Flow_AtItsOwnNaturalWidth_StaysOnOneLine()
    {
        UiRoot root = UiTest.Root(500, 500);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        LayoutFlow layout = new LayoutFlow();
        layout.Gap = 9.7f;
        UiNode flow = UiTest.Add(page, layout);
        UiTest.Add(flow, new UiBox(0, 74.6f, 0, 10));
        UiTest.Add(flow, new UiBox(0, 89.7f, 0, 10));
        root.UpdateLayout();
        Assert.That(flow.Bounds.Size.Y, Is.EqualTo(10));
    }

    // (16.9 + 7.2) - 7.2 is just below 16.9 in float32.
    [Test]
    public void FitScroll_WithPadding_ShowsNoBar()
    {
        UiRoot root = UiTest.Root(500, 500);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        LayoutScroll layout = new LayoutScroll();
        layout.BarThickness = 10;
        UiNode scroll = UiTest.Add(page, layout);
        scroll.Width = SizeSpec.Fixed(100);
        scroll.Padding = new Thickness(0, 7.2f, 0, 0);
        UiTest.Add(scroll, new UiBox(0, 50, 16.9f, 16.9f));
        root.UpdateLayout();
        Assert.That(layout.BarShown, Is.False);
    }
}

[TestFixture]
public class UiGridSpanTests
{
    [Test]
    public void RowSpan_SpreadsItsHeightOverItsRows()
    {
        UiRoot root = UiTest.Root(300, 300);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiNode grid = UiTest.Add(page, new LayoutGrid(new[] { SizeSpec.Fit, SizeSpec.Fit }));
        UiNode tall = UiTest.Add(grid, new UiBox(0, 10, 0, 60));
        tall.LayoutParams = new ParamsGrid(0, 0, rowSpan: 2);
        UiNode top = UiTest.Add(grid, new UiBox(0, 10, 0, 10));
        top.LayoutParams = new ParamsGrid(0, 1);
        UiNode bottom = UiTest.Add(grid, new UiBox(0, 10, 0, 10));
        bottom.LayoutParams = new ParamsGrid(1, 1);
        root.UpdateLayout();
        // Rows of 10 each fall 40 short of the span's 60; each gets 20 more.
        Assert.That(bottom.Bounds.Min.Y, Is.EqualTo(30));
        Assert.That(grid.Bounds.Size.Y, Is.EqualTo(60));
    }
}
