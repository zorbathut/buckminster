using System;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiPinTests
{
    private static (UiRoot Root, UiNode Pins) Setup()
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
        (UiRoot root, UiNode pins) = Setup();
        UiNode node = UiTest.Add(pins, new UiBox(0, 50, 0, 20));
        node.LayoutParams = Pins(new[] { new Pin(0, null, 0, 10) }, new[] { new Pin(1, null, 1, -5) });
        root.UpdateLayout();
        Assert.That(node.Bounds, Is.EqualTo(UiTest.R(10, 175, 50, 20)));
    }

    [Test]
    public void TwoPins_SizeTheChild_AndFractionsPinCenters()
    {
        (UiRoot root, UiNode pins) = Setup();
        UiNode stretched = UiTest.Add(pins, new UiBox(0, 50, 0, 20));
        stretched.LayoutParams = Pins(new[] { new Pin(0, null, 0, 10), new Pin(1, null, 1, -10) }, Array.Empty<Pin>());
        UiNode centered = UiTest.Add(pins, new UiBox(0, 50, 0, 20));
        centered.LayoutParams = Pins(new[] { new Pin(0.5f, null, 0.5f, 0) }, new[] { new Pin(0.5f, null, 0.5f, 0) });
        root.UpdateLayout();
        Assert.That(stretched.Bounds, Is.EqualTo(UiTest.R(10, 0, 280, 20)));
        Assert.That(centered.Bounds, Is.EqualTo(UiTest.R(125, 90, 50, 20)));
    }

    [Test]
    public void SiblingTarget_ResolvesAfterItsTarget()
    {
        (UiRoot root, UiNode pins) = Setup();
        UiNode follower = UiTest.Add(pins, new UiBox(0, 30, 0, 20));
        UiNode leader = UiTest.Add(pins, new UiBox(0, 50, 0, 20));
        leader.LayoutParams = Pins(new[] { new Pin(0, null, 0, 20) }, Array.Empty<Pin>());
        follower.LayoutParams = Pins(new[] { new Pin(0, leader, 1, 5) }, new[] { new Pin(0, leader, 1, 0) });
        root.UpdateLayout();
        Assert.That(follower.Bounds, Is.EqualTo(UiTest.R(75, 20, 30, 20)));
    }

    [Test]
    public void CycleClosingPin_IsRefusedNamingTheChain()
    {
        (UiRoot _, UiNode pins) = Setup();
        UiNode a = UiTest.Add(pins, new UiBox(0, 10, 0, 10));
        UiNode b = UiTest.Add(pins, new UiBox(0, 10, 0, 10));
        a.LayoutParams = Pins(new[] { new Pin(0, b, 1, 0) }, Array.Empty<Pin>());
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => b.LayoutParams = Pins(new[] { new Pin(0, a, 1, 0) }, Array.Empty<Pin>()))!;
        Assert.That(error.Message, Does.Contain($"{b.Id} -> {a.Id} -> {b.Id}"));
        Assert.That(b.LayoutParams, Is.Null);
    }

    [Test]
    public void NonSiblingTarget_IsRefused()
    {
        (UiRoot root, UiNode pins) = Setup();
        UiNode holder = UiTest.Add(pins, new LayoutStack(Axis.Vertical));
        UiNode nested = UiTest.Add(holder, new UiBox(0, 10, 0, 10));
        UiNode node = UiTest.Add(pins, new UiBox(0, 10, 0, 10));
        Assert.Throws<InvalidOperationException>(() => node.LayoutParams = Pins(new[] { new Pin(0, nested, 1, 0) }, Array.Empty<Pin>()));
    }

    [Test]
    public void FitPinContainer_IsReported()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(300, 200);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiNode pins = UiTest.Add(page, new LayoutPin());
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
    private static UiNode PinRoot(UiRoot root)
    {
        Layer layer = root.AddLayer("main");
        layer.Root.Layout = new LayoutPin();
        return layer.Root;
    }

    private static ParamsPin PinTo(UiNode? target)
    {
        return new ParamsPin(new[] { new Pin(0, target, 1, 0) }, Array.Empty<Pin>());
    }

    [Test]
    public void RemovedTarget_FailsOnlyItsDependents()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(300, 100);
        UiNode pins = PinRoot(root);
        UiNode minimap = UiTest.Add(pins, new UiBox(0, 50, 0, 10));
        UiNode compass = UiTest.Add(pins, new UiBox(0, 20, 0, 10));
        compass.LayoutParams = PinTo(minimap);
        UiNode clock = UiTest.Add(pins, new UiBox(0, 20, 0, 10));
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
        UiNode pins = PinRoot(root);
        UiNode a = UiTest.Add(pins, new UiBox(0, 10, 0, 10));
        UiNode b = UiTest.Add(pins, new UiBox(0, 10, 0, 10));
        a.LayoutParams = PinTo(b);
        pins.Remove(b);
        b.LayoutParams = PinTo(a);
        UiNode c = UiTest.Leaf(root, new UiBox(0, 10, 0, 10));
        c.LayoutParams = PinTo(a);
        pins.Add(c);
        Assert.Throws<InvalidOperationException>(() => pins.Add(b));
    }
}
