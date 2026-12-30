using System;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiStackTests
{
    [Test]
    public void Row_GivesChildrenNaturalWidthsAndTheFullHeight_WhenGrowing()
    {
        UiRoot root = UiTest.Root(300, 100);
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        UiNode a = UiTest.Add(row, new UiBox(10, 50, 10, 20));
        UiNode b = UiTest.Add(row, new UiBox(10, 70, 10, 20));
        b.Height = SizeSpec.Grow(1);
        root.UpdateLayout();
        Assert.That(a.Bounds, Is.EqualTo(UiTest.R(0, 0, 50, 20)));
        Assert.That(b.Bounds, Is.EqualTo(UiTest.R(50, 0, 70, 100)));
    }

    [Test]
    public void Row_SharesSpareSpaceByGrowWeight()
    {
        UiRoot root = UiTest.Root(300, 100);
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        UiNode a = UiTest.Add(row, new UiBox(0, 0, 0, 0));
        UiNode b = UiTest.Add(row, new UiBox(0, 0, 0, 0));
        UiNode c = UiTest.Add(row, new UiBox(0, 100, 0, 0));
        a.Width = SizeSpec.Grow(1);
        b.Width = SizeSpec.Grow(3);
        root.UpdateLayout();
        Assert.That(a.Bounds.Size.X, Is.EqualTo(50));
        Assert.That(b.Bounds.Size.X, Is.EqualTo(150));
        Assert.That(c.Bounds.Min.X, Is.EqualTo(200));
    }

    [Test]
    public void Column_StacksWithGapAndAlignsAcross()
    {
        UiRoot root = UiTest.Root(100, 300);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        ((LayoutStack)column.Layout!).Gap = 5;
        UiNode a = UiTest.Add(column, new UiBox(10, 40, 10, 20));
        UiNode b = UiTest.Add(column, new UiBox(10, 40, 10, 20));
        UiNode c = UiTest.Add(column, new UiBox(10, 40, 10, 20));
        b.AlignInline = Align.Center;
        c.AlignInline = Align.End;
        root.UpdateLayout();
        Assert.That(a.Bounds, Is.EqualTo(UiTest.R(0, 0, 40, 20)));
        Assert.That(b.Bounds, Is.EqualTo(UiTest.R(30, 25, 40, 20)));
        Assert.That(c.Bounds, Is.EqualTo(UiTest.R(60, 50, 40, 20)));
    }

    [Test]
    public void Padding_InsetsContentAndCountsInTheMeasure()
    {
        UiRoot root = UiTest.Root(300, 300);
        UiNode outer = UiTest.Layer(root, Axis.Vertical);
        UiNode panel = UiTest.Add(outer, new LayoutStack(Axis.Vertical));
        panel.Padding = new Thickness(5, 6, 7, 8);
        UiNode inner = UiTest.Add(panel, new UiBox(0, 40, 0, 20));
        root.UpdateLayout();
        Assert.That(panel.Bounds, Is.EqualTo(UiTest.R(0, 0, 52, 34)));
        Assert.That(inner.Bounds, Is.EqualTo(UiTest.R(5, 6, 40, 20)));
    }

    [Test]
    public void FixedSize_IgnoresContent()
    {
        UiRoot root = UiTest.Root(300, 300);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode node = UiTest.Add(column, new UiBox(100, 200, 100, 200));
        node.Width = SizeSpec.Fixed(30);
        node.Height = SizeSpec.Fixed(40);
        root.UpdateLayout();
        Assert.That(node.Bounds.Size, Is.EqualTo(new Vector2F(30, 40)));
    }

    [Test]
    public void MinAndMax_ClampTheMeasure_AndMaxBeatsTheContentMinimum()
    {
        UiRoot root = UiTest.Root(300, 300);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiNode small = UiTest.Add(column, new UiBox(0, 10, 0, 10));
        small.MinWidth = 60;
        UiNode capped = UiTest.Add(column, new UiBox(80, 100, 0, 10));
        capped.MaxWidth = 50;
        root.UpdateLayout();
        Assert.That(small.Bounds.Size.X, Is.EqualTo(60));
        Assert.That(capped.Bounds.Size.X, Is.EqualTo(50));
    }

    [Test]
    public void RowOfWrappingTexts_IsExactInOnePass()
    {
        // In a 120-wide row, "dd ee" (min 20, natural 50) has the smaller gap and reaches its natural width; "aaa bbb ccc" (min 30, natural 110) gets the other 70 and wraps to two lines. The row's height comes out right without a second pass.
        UiRoot root = UiTest.Root(120, 500);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiNode row = UiTest.Add(page, new LayoutStack(Axis.Horizontal));
        UiNode first = UiTest.Add(row, new UiMonoText("aaa bbb ccc"));
        UiNode second = UiTest.Add(row, new UiMonoText("dd ee"));
        root.UpdateLayout();
        Assert.That(second.Bounds.Size.X, Is.EqualTo(50));
        Assert.That(first.Bounds.Size.X, Is.EqualTo(70));
        Assert.That(first.Bounds.Size.Y, Is.EqualTo(2 * UiMonoText.LineHeight));
        Assert.That(row.Bounds.Size.Y, Is.EqualTo(2 * UiMonoText.LineHeight));
    }

    [Test]
    public void Overflow_KeepsMinimumsAndRunsPastTheEnd()
    {
        UiRoot root = UiTest.Root(50, 100);
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        UiNode a = UiTest.Add(row, new UiBox(40, 40, 10, 10));
        UiNode b = UiTest.Add(row, new UiBox(40, 40, 10, 10));
        root.UpdateLayout();
        Assert.That(a.Bounds.Size.X, Is.EqualTo(40));
        Assert.That(b.Bounds, Is.EqualTo(UiTest.R(40, 0, 40, 10)));
    }
}
