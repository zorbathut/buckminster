using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiNodeValueTests
{
    [Test]
    public void SizeSpecs_RefuseNonFiniteNegativeAndZeroWeights()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SizeSpec.Fixed(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => SizeSpec.Fixed(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => SizeSpec.Fixed(float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => SizeSpec.Grow(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SizeSpec.Grow(float.NaN));
    }

    [Test]
    public void Bounds_RefuseBadValuesAndMinAboveMax()
    {
        UiRoot root = UiTest.Root(100, 100);
        Node node = root.CreateNode();
        Assert.Throws<ArgumentOutOfRangeException>(() => node.MinWidth = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => node.MinWidth = float.PositiveInfinity);
        Assert.Throws<ArgumentOutOfRangeException>(() => node.MaxHeight = float.NaN);
        Assert.Throws<ArgumentOutOfRangeException>(() => node.Padding = new Thickness(0, -1, 0, 0));
        node.MaxWidth = 10;
        Assert.Throws<ArgumentOutOfRangeException>(() => node.MinWidth = 20);
        node.MinHeight = 10;
        Assert.Throws<ArgumentOutOfRangeException>(() => node.MaxHeight = 5);
    }

    [Test]
    public void SettingEqualValues_InvalidatesNothing()
    {
        UiRoot root = UiTest.Root(100, 100);
        Node page = UiTest.Layer(root, Axis.Vertical);
        UiBox box = new UiBox(0, 10, 0, 10);
        Node node = UiTest.Add(page, box);
        node.Width = SizeSpec.Grow(1);
        root.UpdateLayout();
        int calls = box.Calls;
        int arranges = box.ArrangeCalls;
        node.Width = SizeSpec.Grow(1);
        node.Height = SizeSpec.Fit;
        node.Padding = default;
        node.AlignInline = Align.Start;
        node.MaxWidth = float.PositiveInfinity;
        node.Layout = box;
        node.Direction = Direction.Inherit;
        root.UpdateLayout();
        Assert.That(box.Calls, Is.EqualTo(calls));
        Assert.That(box.ArrangeCalls, Is.EqualTo(arranges));
    }

    [Test]
    public void LayoutReturningMinAboveNatural_IsReported()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(100, 100);
        Node page = UiTest.Layer(root, Axis.Vertical);
        UiTest.Add(page, new UiBox(50, 10, 0, 10));
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("returned Min 50, Natural 10"));
        root.UpdateLayout();
    }
}

[TestFixture]
public class UiTreeTests
{
    [Test]
    public void InsertMoveAndRemove_ReorderLayout()
    {
        UiRoot root = UiTest.Root(300, 100);
        Node row = UiTest.Layer(root, Axis.Horizontal);
        Node a = UiTest.Add(row, new UiBox(0, 10, 0, 10));
        Node b = UiTest.Add(row, new UiBox(0, 20, 0, 10));
        Node c = UiTest.Leaf(root, new UiBox(0, 30, 0, 10));
        row.Insert(NodeSlot.Items, 0, c);
        root.UpdateLayout();
        Assert.That(a.Bounds.Min.X, Is.EqualTo(30));
        row.Move(c, 2);
        root.UpdateLayout();
        Assert.That(c.Bounds.Min.X, Is.EqualTo(30));
        row.Remove(a);
        root.UpdateLayout();
        Assert.That(a.IsPlaced, Is.False);
        Assert.That(b.Bounds.Min.X, Is.EqualTo(0));
        Assert.That(row.Children, Is.EqualTo(new[] { b, c }));
    }

    [Test]
    public void Reparenting_LaysOutUnderTheNewParent()
    {
        UiRoot root = UiTest.Root(300, 100);
        Node row = UiTest.Layer(root, Axis.Horizontal);
        Node first = UiTest.Add(row, new LayoutStack(Axis.Vertical));
        UiTest.Add(row, new UiBox(0, 50, 0, 10));
        Node second = UiTest.Add(row, new LayoutStack(Axis.Vertical));
        Node moving = UiTest.Add(first, new UiBox(0, 40, 0, 10));
        root.UpdateLayout();
        first.Remove(moving);
        second.Add(moving);
        root.UpdateLayout();
        Assert.That(first.Bounds.Size.X, Is.EqualTo(0));
        Assert.That(moving.AbsoluteRect.Min.X, Is.EqualTo(50));
    }

    [Test]
    public void BadAttachments_AreRefused()
    {
        UiRoot root = UiTest.Root(100, 100);
        Node page = UiTest.Layer(root, Axis.Vertical);
        Node child = UiTest.Add(page, new LayoutStack(Axis.Vertical));
        Node grandchild = UiTest.Add(child, null);
        // Already parented, an ancestor under its descendant, a node of another root, and a layer root.
        Assert.Throws<InvalidOperationException>(() => page.Add(grandchild));
        child.Remove(grandchild);
        Assert.Throws<InvalidOperationException>(() => grandchild.Add(grandchild));
        Node detached = root.CreateNode();
        detached.Layout = new LayoutStack(Axis.Vertical);
        detached.Add(grandchild);
        Assert.Throws<InvalidOperationException>(() => grandchild.Add(detached));
        Assert.Throws<InvalidOperationException>(() => page.Add(UiTest.Root(10, 10).CreateNode()));
        Assert.Throws<InvalidOperationException>(() => child.Add(page));
        Assert.Throws<InvalidOperationException>(() => page.Remove(grandchild));
    }

    [Test]
    public void NodeIds_AreNeverReused()
    {
        UiRoot root = UiTest.Root(100, 100);
        Node page = UiTest.Layer(root, Axis.Vertical);
        Node first = UiTest.Add(page, null);
        page.Remove(first);
        Node second = root.CreateNode();
        Assert.That(second.Id, Is.Not.EqualTo(first.Id));
        Assert.That(second.Id.Value, Is.GreaterThan(first.Id.Value));
    }
}
