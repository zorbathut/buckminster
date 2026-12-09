using System;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiPinTests
{
    private static (UiRoot Root, Node Pins) Setup()
    {
        UiRoot root = UiTest.Root(300, 200);
        Layer layer = root.AddLayer("main");
        layer.Root.Layout = new LayoutPin();
        return (root, layer.Root);
    }

    private static ParamsPin Pins(Pin[] inline, Pin[] block)
    {
        return new ParamsPin(inline, block);
    }

    [Test]
    public void OnePin_PositionsAtNaturalSize()
    {
        (UiRoot root, Node pins) = Setup();
        Node node = UiTest.Add(pins, new UiBox(0, 50, 0, 20));
        node.LayoutParams = Pins(new[] { new Pin(0, null, 0, 10) }, new[] { new Pin(1, null, 1, -5) });
        root.UpdateLayout();
        Assert.That(node.Bounds, Is.EqualTo(UiTest.R(10, 175, 50, 20)));
    }

    [Test]
    public void TwoPins_SizeTheChild_AndFractionsPinCenters()
    {
        (UiRoot root, Node pins) = Setup();
        Node stretched = UiTest.Add(pins, new UiBox(0, 50, 0, 20));
        stretched.LayoutParams = Pins(new[] { new Pin(0, null, 0, 10), new Pin(1, null, 1, -10) }, Array.Empty<Pin>());
        Node centered = UiTest.Add(pins, new UiBox(0, 50, 0, 20));
        centered.LayoutParams = Pins(new[] { new Pin(0.5f, null, 0.5f, 0) }, new[] { new Pin(0.5f, null, 0.5f, 0) });
        root.UpdateLayout();
        Assert.That(stretched.Bounds, Is.EqualTo(UiTest.R(10, 0, 280, 20)));
        Assert.That(centered.Bounds, Is.EqualTo(UiTest.R(125, 90, 50, 20)));
    }

    [Test]
    public void SiblingTarget_ResolvesAfterItsTarget()
    {
        (UiRoot root, Node pins) = Setup();
        Node follower = UiTest.Add(pins, new UiBox(0, 30, 0, 20));
        Node leader = UiTest.Add(pins, new UiBox(0, 50, 0, 20));
        leader.LayoutParams = Pins(new[] { new Pin(0, null, 0, 20) }, Array.Empty<Pin>());
        follower.LayoutParams = Pins(new[] { new Pin(0, leader, 1, 5) }, new[] { new Pin(0, leader, 1, 0) });
        root.UpdateLayout();
        Assert.That(follower.Bounds, Is.EqualTo(UiTest.R(75, 20, 30, 20)));
    }

    [Test]
    public void CycleClosingPin_IsRefusedNamingTheChain()
    {
        (UiRoot _, Node pins) = Setup();
        Node a = UiTest.Add(pins, new UiBox(0, 10, 0, 10));
        Node b = UiTest.Add(pins, new UiBox(0, 10, 0, 10));
        a.LayoutParams = Pins(new[] { new Pin(0, b, 1, 0) }, Array.Empty<Pin>());
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => b.LayoutParams = Pins(new[] { new Pin(0, a, 1, 0) }, Array.Empty<Pin>()))!;
        Assert.That(error.Message, Does.Contain($"{b.Id} -> {a.Id} -> {b.Id}"));
        Assert.That(b.LayoutParams, Is.Null);
    }

    [Test]
    public void NonSiblingTarget_IsRefused()
    {
        (UiRoot root, Node pins) = Setup();
        Node holder = UiTest.Add(pins, new LayoutStack(Axis.Vertical));
        Node nested = UiTest.Add(holder, new UiBox(0, 10, 0, 10));
        Node node = UiTest.Add(pins, new UiBox(0, 10, 0, 10));
        Assert.Throws<InvalidOperationException>(() => node.LayoutParams = Pins(new[] { new Pin(0, nested, 1, 0) }, Array.Empty<Pin>()));
    }

    [Test]
    public void FitPinContainer_IsReported()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(300, 200);
        Node page = UiTest.Layer(root, Axis.Vertical);
        Node pins = UiTest.Add(page, new LayoutPin());
        UiTest.Add(pins, new UiBox(0, 10, 0, 10));
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("give it a Fixed or Grow width"));
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("give it a Fixed or Grow height"));
        root.UpdateLayout();
        Assert.That(pins.Children[0].IsPlaced, Is.False);
    }
}

[TestFixture]
public class UiPinEdgeTests
{
    private static Node PinRoot(UiRoot root)
    {
        Layer layer = root.AddLayer("main");
        layer.Root.Layout = new LayoutPin();
        return layer.Root;
    }

    private static ParamsPin PinTo(Node? target)
    {
        return new ParamsPin(new[] { new Pin(0, target, 1, 0) }, Array.Empty<Pin>());
    }

    [Test]
    public void RemovedTarget_FailsOnlyItsDependents()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(300, 100);
        Node pins = PinRoot(root);
        Node minimap = UiTest.Add(pins, new UiBox(0, 50, 0, 10));
        Node compass = UiTest.Add(pins, new UiBox(0, 20, 0, 10));
        compass.LayoutParams = PinTo(minimap);
        Node clock = UiTest.Add(pins, new UiBox(0, 20, 0, 10));
        root.UpdateLayout();
        pins.Remove(minimap);
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"child {compass.Id} pins to node {minimap.Id}, which is no longer its sibling"));
        root.UpdateLayout();
        Assert.That(compass.IsPlaced, Is.False);
        Assert.That(clock.IsPlaced, Is.True);
    }

    // A cycle can be built through a detached node, which isn't validated until attached; validation must stay bounded and refuse it then.
    [Test]
    public void CycleBuiltThroughADetachedNode_IsRefusedWithoutRunningAway()
    {
        UiRoot root = UiTest.Root(300, 100);
        Node pins = PinRoot(root);
        Node a = UiTest.Add(pins, new UiBox(0, 10, 0, 10));
        Node b = UiTest.Add(pins, new UiBox(0, 10, 0, 10));
        a.LayoutParams = PinTo(b);
        pins.Remove(b);
        b.LayoutParams = PinTo(a);
        Node c = UiTest.Leaf(root, new UiBox(0, 10, 0, 10));
        c.LayoutParams = PinTo(a);
        pins.Add(c);
        Assert.Throws<InvalidOperationException>(() => pins.Add(b));
    }
}
