using System;
using System.Collections.Generic;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiNodeSlotTests
{
    private static UiNode Box(UiRoot root, float width)
    {
        return UiTest.Leaf(root, new UiBox(0, width, 0, 10));
    }

    [Test]
    public void SingleSlot_RefusesASecondChild()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode box = UiTest.Leaf(root, new LayoutCheck());
        UiNode first = Box(root, 10);
        UiNode second = Box(root, 10);
        box.Add(first);
        Assert.Throws<InvalidOperationException>(() => box.Add(second));
        Assert.Throws<InvalidOperationException>(() => box.Insert(Slot.Content, 0, second));
        Assert.That(second.Parent, Is.Null);
        Assert.That(box.Children, Is.EqualTo(new[] { first }));
    }

    [Test]
    public void SlotlessLayout_RefusesChildren()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode label = UiTest.Leaf(root, new LayoutText("text"));
        UiNode child = Box(root, 10);
        Assert.Throws<InvalidOperationException>(() => label.Add(child));
        Assert.Throws<InvalidOperationException>(() => label.Add(Slot.Children, child));
        Assert.That(child.Parent, Is.Null);
    }

    [Test]
    public void SeveralSlots_RefuseAnUnnamedAdd_AndAForeignSlot()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode row = UiTest.Leaf(root, new UiTwoSlots());
        UiNode child = Box(root, 10);
        Assert.Throws<InvalidOperationException>(() => row.Add(child));
        Assert.Throws<InvalidOperationException>(() => row.Add(Slot.Children, child));
        Assert.Throws<InvalidOperationException>(() => row.ChildrenIn(Slot.Children));
        Assert.That(child.Parent, Is.Null);
    }

    [Test]
    public void Children_FollowTheSlotOrder_AndEachSlotsOwn()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode row = UiTest.Leaf(root, new UiTwoSlots());
        UiNode a = Box(root, 20);
        UiNode b = Box(root, 30);
        UiNode lead = Box(root, 10);
        row.Add(UiTwoSlots.Rest, a);
        row.Add(UiTwoSlots.Rest, b);
        row.Add(UiTwoSlots.Lead, lead);
        Assert.That(row.Children, Is.EqualTo(new[] { lead, a, b }));
        Assert.That(row.ChildrenIn(UiTwoSlots.Rest), Is.EqualTo(new[] { a, b }));
        Assert.That(row.ChildrenIn(UiTwoSlots.Lead), Is.EqualTo(new[] { lead }));
        Assert.That(lead.ParentSlot, Is.SameAs(UiTwoSlots.Lead));
        Assert.That(a.ParentSlot, Is.SameAs(UiTwoSlots.Rest));
        row.Remove(lead);
        Assert.That(lead.ParentSlot, Is.Null);
        Assert.That(row.Children, Is.EqualTo(new[] { a, b }));
        row.Add(UiTwoSlots.Lead, lead);
        row.Remove(a);
        Assert.That(row.Children, Is.EqualTo(new[] { lead, b }));
    }

    [Test]
    public void TwoSlotLayout_MeasuresAndArrangesFromBoth()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiNode row = UiTest.Add(page, new UiTwoSlots());
        UiNode a = Box(root, 20);
        UiNode lead = Box(root, 10);
        row.Add(UiTwoSlots.Rest, a);
        row.Add(UiTwoSlots.Lead, lead);
        root.UpdateLayout();
        Assert.That(row.Bounds.Size.X, Is.EqualTo(30));
        Assert.That(lead.Bounds.Min.X, Is.EqualTo(0));
        Assert.That(a.Bounds.Min.X, Is.EqualTo(10));
    }

    [Test]
    public void InsertAndMove_IndexWithinTheirSlot()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode row = UiTest.Leaf(root, new UiTwoSlots());
        UiNode lead = Box(root, 10);
        UiNode a = Box(root, 10);
        UiNode b = Box(root, 10);
        UiNode c = Box(root, 10);
        row.Add(UiTwoSlots.Lead, lead);
        row.Add(UiTwoSlots.Rest, a);
        row.Add(UiTwoSlots.Rest, b);
        row.Insert(UiTwoSlots.Rest, 0, c);
        Assert.That(row.Children, Is.EqualTo(new[] { lead, c, a, b }));
        row.Move(b, 0);
        Assert.That(row.Children, Is.EqualTo(new[] { lead, b, c, a }));
        Assert.Throws<ArgumentOutOfRangeException>(() => row.Move(b, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => row.Insert(UiTwoSlots.Rest, 4, Box(root, 10)));
    }

    [Test]
    public void SwapToALayoutWithTheSameSlots_KeepsTheChildren()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiNode a = UiTest.Add(page, new UiBox(0, 10, 0, 10));
        UiNode b = UiTest.Add(page, new UiBox(0, 10, 0, 10));
        page.Layout = new LayoutFlow();
        Assert.That(page.ChildrenIn(Slot.Children), Is.EqualTo(new[] { a, b }));
        root.UpdateLayout();
        Assert.That(b.Bounds.Min.X, Is.EqualTo(10));
    }

    [Test]
    public void SwapThatWouldStrandChildren_IsRefused()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode node = UiTest.Leaf(root, new LayoutStack(Axis.Vertical));
        LayoutStack stack = (LayoutStack)node.Layout!;
        UiNode child = Box(root, 10);
        node.Add(child);
        Assert.Throws<InvalidOperationException>(() => node.Layout = new LayoutScroll());
        Assert.Throws<InvalidOperationException>(() => node.Layout = new LayoutText("text"));
        Assert.Throws<InvalidOperationException>(() => node.Layout = null);
        Assert.That(node.Layout, Is.SameAs(stack));
        Assert.That(node.Slots, Is.EqualTo(new[] { Slot.Children }));
        Assert.That(node.Children, Is.EqualTo(new[] { child }));
        Assert.That(child.Parent, Is.SameAs(node));
        Assert.That(child.ParentSlot, Is.SameAs(Slot.Children));
        node.Remove(child);
        node.Layout = new LayoutText("text");
        Assert.That(node.Layout, Is.InstanceOf<LayoutText>());
    }

    [Test]
    public void SwapToALayoutThatDoesntReadTheChildrensParams_IsRefused()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode node = UiTest.Leaf(root, new LayoutPin());
        UiNode child = Box(root, 10);
        child.LayoutParams = new ParamsPin([new Pin(0, null, 0, 0)], []);
        node.Add(child);
        Assert.Throws<InvalidOperationException>(() => node.Layout = new LayoutGrid([SizeSpec.Fit]));
        Assert.Throws<InvalidOperationException>(() => node.Layout = new LayoutStack(Axis.Vertical));
        Assert.That(node.Layout, Is.InstanceOf<LayoutPin>());
    }

    [Test]
    public void SlotsNamedAlike_InOneLayout_AreRefused()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode node = new UiNode();
        Assert.Throws<InvalidOperationException>(() => node.Layout = new UiTwoSlots { Duplicate = true });
        Assert.That(node.Layout, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RealizingOutsideAListSlotOfTheLayout_FailsItsArrange(bool single)
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(200, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiProbeLayout layout = new UiProbeLayout { SlotList = single ? [Slot.Content] : UiTest.ItemsOnly };
        UiNode probe = UiTest.Add(page, layout);
        UiNode realized = Box(root, 10);
        layout.OnArrange = context => context.Realize(Slot.Content, realized);
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"node {probe.Id}'s layout"));
        root.UpdateLayout();
        Assert.That(realized.Parent, Is.Null);
    }

    [Test]
    public void RealizedChildren_SitBesideAuthoredOnes_AndOnlyTheirLayoutReleasesThem()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiProbeLayout layout = new UiProbeLayout();
        UiNode probe = UiTest.Add(page, layout);
        UiNode authored = UiTest.Add(probe, new UiBox(0, 10, 0, 10));
        UiNode realized = Box(root, 10);
        layout.OnArrange = context =>
        {
            if (realized.Parent == null)
            {
                context.Realize(Slot.Children, realized);
            }
        };
        root.UpdateLayout();
        Assert.That(probe.ChildrenIn(Slot.Children), Is.EqualTo(new[] { authored, realized }));
        Assert.That(realized.IsRealized, Is.True);
        Assert.That(realized.ParentSlot, Is.SameAs(Slot.Children));
        Assert.Throws<InvalidOperationException>(() => probe.Remove(realized));
        Assert.That(realized.IsPlaced, Is.True);
    }

    [Test]
    public void ParamsTheLayoutDoesntRead_AreRefusedWhenAddedOrSet()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode stack = UiTest.Leaf(root, new LayoutStack(Axis.Vertical));
        UiNode pins = UiTest.Leaf(root, new LayoutPin());
        UiNode pinned = Box(root, 10);
        pinned.LayoutParams = new ParamsPin([new Pin(0, null, 0, 0)], []);
        Assert.Throws<InvalidOperationException>(() => stack.Add(pinned));
        Assert.That(pinned.Parent, Is.Null);
        pins.Add(pinned);
        Assert.Throws<InvalidOperationException>(() => pinned.LayoutParams = new ParamsGrid(0, 0));
        Assert.That(pinned.LayoutParams, Is.InstanceOf<ParamsPin>());
        UiNode stacked = Box(root, 10);
        stack.Add(stacked);
        Assert.Throws<InvalidOperationException>(() => stacked.LayoutParams = new ParamsPin([], []));
        Assert.That(stacked.LayoutParams, Is.Null);
    }

    [Test]
    public void SlotsNamedAlike_AreTheSameSlot_SoASwapKeepsTheirChildren()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode node = UiTest.Leaf(root, new LayoutStack(Axis.Vertical));
        UiNode child = Box(root, 10);
        node.Add(child);
        Slot own = Slot.Many("children");
        node.Layout = new UiProbeLayout { SlotList = [own] };
        Assert.That(node.Children, Is.EqualTo(new[] { child }));
        Assert.That(node.ChildrenIn(Slot.Children), Is.EqualTo(new[] { child }));
        Assert.That(child.ParentSlot, Is.SameAs(own));
    }

    [Test]
    public void SwapToASingleSlotOfTheSameName_KeepsOneChild_AndRefusesSeveral()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode node = UiTest.Leaf(root, new LayoutStack(Axis.Vertical));
        UiNode first = Box(root, 10);
        UiNode second = Box(root, 10);
        node.Add(first);
        node.Add(second);
        Slot single = Slot.One("children");
        Assert.Throws<InvalidOperationException>(() => node.Layout = new UiProbeLayout { SlotList = [single] });
        Assert.That(node.Layout, Is.InstanceOf<LayoutStack>());
        node.Remove(second);
        node.Layout = new UiProbeLayout { SlotList = [single] };
        Assert.Throws<InvalidOperationException>(() => node.Add(Slot.Children, second));
        Assert.That(first.ParentSlot!.IsMany, Is.False);
    }

    [Test]
    public void Swap_ReleasesWhatTheOldLayoutRealized()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiProbeLayout layout = new UiProbeLayout();
        UiNode probe = UiTest.Add(page, layout);
        UiNode realized = Box(root, 10);
        layout.OnArrange = context =>
        {
            if (realized.Parent == null)
            {
                context.Realize(Slot.Children, realized);
            }
        };
        root.UpdateLayout();
        probe.Layout = new UiBox(0, 10, 0, 10);
        Assert.That(realized.Parent, Is.Null);
        Assert.That(realized.IsRealized, Is.False);
        Assert.That(probe.Children, Is.Empty);
    }

    [Test]
    public void Swap_AsksTheNewLayoutAboutTheChildrensParams()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode node = UiTest.Leaf(root, new UiProbeLayout { ParamsOf = typeof(UiPlaceParams) });
        UiNode child = Box(root, 10);
        child.LayoutParams = new UiPlaceParams(UiTest.R(0, 0, 10, 10));
        node.Add(child);
        Assert.Throws<InvalidOperationException>(() => node.Layout = new UiProbeLayout { ParamsOf = typeof(UiPlaceParams), RefuseParams = true });
        Assert.That(((UiProbeLayout)node.Layout!).RefuseParams, Is.False);
        node.Layout = new UiProbeLayout { ParamsOf = typeof(UiPlaceParams) };
        Assert.That(node.Children, Is.EqualTo(new[] { child }));
    }

    [Test]
    public void RealizingAChildWhoseParamsTheLayoutDoesntRead_FailsItsArrange()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(200, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiProbeLayout layout = new UiProbeLayout();
        UiNode probe = UiTest.Add(page, layout);
        UiNode realized = Box(root, 10);
        realized.LayoutParams = new UiPlaceParams(UiTest.R(0, 0, 10, 10));
        layout.OnArrange = context => context.Realize(Slot.Children, realized);
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"node {probe.Id}'s layout") && record.Message.Contains(nameof(UiPlaceParams)));
        root.UpdateLayout();
        Assert.That(realized.Parent, Is.Null);
    }

    [Test]
    public void SlotEquality_IsByName_WhateverTheShape()
    {
        Slot list = Slot.Many("Body");
        Slot single = Slot.One("Body");
        Slot? none = null;
        Assert.That(list == single, Is.True);
        Assert.That(list != Slot.Many("Header"), Is.True);
        Assert.That(none == null, Is.True);
        Assert.That(list == none, Is.False);
        Assert.That(none == list, Is.False);
        Dictionary<Slot, int> keyed = new Dictionary<Slot, int> { [list] = 1 };
        Assert.That(keyed[single], Is.EqualTo(1));
    }
}
