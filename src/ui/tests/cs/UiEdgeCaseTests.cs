using System;
using System.Numerics;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiRootEdgeTests
{
    [Test]
    public void SurfaceResize_RelaysOut()
    {
        UiRoot root = UiTest.Root(300, 100);
        Node row = UiTest.Layer(root, Axis.Horizontal);
        Node fill = UiTest.Add(row, new UiBox(0, 10, 0, 10));
        fill.Width = SizeSpec.Grow(1);
        root.UpdateLayout();
        root.SurfaceSize = new Vector2(500, 100);
        root.UpdateLayout();
        Assert.That(fill.Bounds.Size.X, Is.EqualTo(500));
    }

    [Test]
    public void LayerRoot_RefusesSizeRulesItWouldIgnore()
    {
        UiRoot root = UiTest.Root(300, 100);
        Layer layer = root.AddLayer("main");
        Assert.Throws<InvalidOperationException>(() => layer.Root.Width = SizeSpec.Fixed(10));
        Assert.Throws<InvalidOperationException>(() => layer.Root.MaxHeight = 10);
    }

    [Test]
    public void ChildrenWithoutALayout_AreReported()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(300, 100);
        Layer layer = root.AddLayer("main");
        Node child = UiTest.Add(layer.Root, new UiBox(0, 10, 0, 10));
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("has children but no layout"));
        root.UpdateLayout();
        Assert.That(child.IsPlaced, Is.False);
    }

    [Test]
    public void RealizingWithoutABoundary_LeavesAncestorsClean()
    {
        UiRoot root = UiTest.Root(300, 300);
        Node column = UiTest.Layer(root, Axis.Vertical);
        UiBox sibling = new UiBox(0, 10, 0, 10);
        UiTest.Add(column, sibling);
        Node list = UiTest.Add(column, new UiVirtualList(100));
        list.Width = SizeSpec.Grow(1);
        list.Height = SizeSpec.Grow(1);
        root.UpdateLayout();
        int calls = sibling.Calls;
        int arranges = sibling.ArrangeCalls;
        root.UpdateLayout();
        Assert.That(sibling.Calls, Is.EqualTo(calls));
        Assert.That(sibling.ArrangeCalls, Is.EqualTo(arranges));
    }
}

[TestFixture]
public class UiPopupEdgeTests
{
    [Test]
    public void PlacementSetter_RefusesATargetThatLaysOutLater()
    {
        UiRoot root = UiTest.Root(200, 100);
        Node page = UiTest.Layer(root, Axis.Vertical);
        Node button = UiTest.Add(page, new UiBox(0, 50, 0, 20));
        Layer popups = root.AddLayer("popup");
        Placement below = new Placement(button, PlacementSide.Bottom, Align.Start, Vector2.Zero, false, false);
        Popup first = popups.Open(UiTest.Leaf(root, new UiBox(0, 10, 0, 10)), button, below);
        Popup second = popups.Open(UiTest.Leaf(root, new UiBox(0, 10, 0, 10)), button, below);
        Assert.Throws<InvalidOperationException>(() => first.Placement = below with { Target = second.Content });
        Assert.Throws<InvalidOperationException>(() => first.Placement = below with { Target = UiTest.Root(10, 10).CreateNode() });
        Assert.That(first.Placement, Is.EqualTo(below));
    }

    [Test]
    public void Content_InheritsDirectionFromItsOwner()
    {
        UiRoot root = UiTest.Root(200, 100);
        Node page = UiTest.Layer(root, Axis.Vertical);
        page.Direction = Direction.Rtl;
        Node button = UiTest.Add(page, new UiBox(0, 50, 0, 20));
        Layer popups = root.AddLayer("popup");
        Node menu = UiTest.Leaf(root, new LayoutStack(Axis.Horizontal));
        menu.Width = SizeSpec.Fixed(100);
        Node item = UiTest.Add(menu, new UiBox(0, 30, 0, 10));
        popups.Open(menu, button, new Placement(button, PlacementSide.Bottom, Align.Start, Vector2.Zero, false, false));
        root.UpdateLayout();
        Assert.That(menu.EffectiveDirection, Is.EqualTo(Direction.Rtl));
        Assert.That(item.Bounds.Position.X, Is.EqualTo(70));
        page.Direction = Direction.Ltr;
        root.UpdateLayout();
        Assert.That(item.Bounds.Position.X, Is.EqualTo(0));
    }
}
