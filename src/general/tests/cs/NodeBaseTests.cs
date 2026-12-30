using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace Buckminster.Tests;

// A tree of its own: the least a node type puts on the base.
public abstract class TwigNode : NodeBase<TwigNode>
{
    private readonly NodeLinks<TwigNode> links;

    protected TwigNode() : base(out NodeLinks<TwigNode> given)
    {
        links = given;
    }

    public void Insert(Slot slot, int index, TwigNode child)
    {
        CheckChild(slot, child);
        links.Link(slot, index, child);
    }

    public void Add(Slot slot, TwigNode child)
    {
        Insert(slot, Children(slot).Count, child);
    }

    public void MoveTo(TwigNode child, int index)
    {
        links.Reorder(child, index);
    }

    public void Remove(TwigNode child)
    {
        links.Unlink(child);
    }

    // What a tree that saves its nodes does: writes the structure out and hands it to another node.
    public void TakeStructureOf(TwigNode other)
    {
        links.Restore(other.Parent, other.ParentSlot, new List<TwigNode>(other.AllChildren));
    }
}

public class TwigLeaf : TwigNode
{
    public TwigLeaf(string name)
    {
        Name = name;
    }
}

public class TwigBranch : TwigNode
{
    public static readonly Slot Tip = Slot.One("tip");

    public int Declarations;

    public TwigBranch()
    {
        Name = "branch";
    }

    protected override void DeclareSlots(SlotDeclarations<TwigNode> slots)
    {
        base.DeclareSlots(slots);
        ++Declarations;
        slots.Declare<TwigLeaf>(Tip);
        slots.Declare<TwigNode>(Slot.Children);
    }
}

public class TwigLeafBranch : TwigBranch
{
    protected override void DeclareSlots(SlotDeclarations<TwigNode> slots)
    {
        base.DeclareSlots(slots);
        slots.Narrow<TwigLeaf>(Slot.Children);
    }
}

public class TwigDoubled : TwigBranch
{
    protected override void DeclareSlots(SlotDeclarations<TwigNode> slots)
    {
        base.DeclareSlots(slots);
        slots.Declare<TwigNode>(Slot.Many("tip"));
    }
}

public class TwigWidened : TwigLeafBranch
{
    protected override void DeclareSlots(SlotDeclarations<TwigNode> slots)
    {
        base.DeclareSlots(slots);
        slots.Narrow<TwigNode>(Slot.Children);
    }
}

// Asks for its own children to decide its slots, which needs its slots.
public class TwigSelfSeeking : TwigNode
{
    protected override void DeclareSlots(SlotDeclarations<TwigNode> slots)
    {
        base.DeclareSlots(slots);
        if (Children(Slot.Children).Count == 0)
        {
            slots.Declare<TwigNode>(Slot.Children);
        }
    }
}

[TestFixture]
public class NodeBaseTests
{
    private static string Names(IEnumerable<TwigNode> nodes)
    {
        return string.Join(" ", nodes.Select(node => node.Name));
    }

    private static TwigBranch Filled()
    {
        TwigBranch branch = new TwigBranch();
        branch.Add(Slot.Children, new TwigLeaf("a"));
        branch.Add(Slot.Children, new TwigLeaf("b"));
        branch.Add(Slot.Children, new TwigLeaf("c"));
        branch.Add(TwigBranch.Tip, new TwigLeaf("tip"));
        return branch;
    }

    [Test]
    public void Children_KeepTheirSlotsOrder_WhateverOrderTheyWereAddedIn()
    {
        TwigBranch branch = Filled();
        Assert.That(Names(branch.AllChildren), Is.EqualTo("tip a b c"));
        Assert.That(Names(branch.Children(Slot.Children)), Is.EqualTo("a b c"));
        Assert.That(branch.Child(TwigBranch.Tip)!.Name, Is.EqualTo("tip"));
        Assert.That((branch.AllChildren[1].Parent, branch.AllChildren[1].ParentSlot), Is.EqualTo(((TwigNode?)branch, (Slot?)Slot.Children)));
    }

    [Test]
    public void InsertReorderAndRemove_KeepEveryViewInStep()
    {
        TwigBranch branch = Filled();
        IReadOnlyList<TwigNode> all = branch.AllChildren;
        IReadOnlyList<TwigNode> children = branch.Children(Slot.Children);
        branch.Insert(Slot.Children, 1, new TwigLeaf("x"));
        Assert.That((Names(all), Names(children)), Is.EqualTo(("tip a x b c", "a x b c")));
        branch.MoveTo(children[0], 3);
        Assert.That((Names(all), Names(children)), Is.EqualTo(("tip x b c a", "x b c a")));
        TwigNode removed = children[1];
        branch.Remove(removed);
        Assert.That((Names(all), Names(children)), Is.EqualTo(("tip x c a", "x c a")));
        Assert.That((removed.Parent, removed.ParentSlot), Is.EqualTo(((TwigNode?)null, (Slot?)null)));
        branch.Add(Slot.Children, removed);
        Assert.That(Names(all), Is.EqualTo("tip x c a b"));
    }

    [Test]
    public void AViewOfANodeWithNoChildren_ShowsTheFirstOneAdded()
    {
        TwigBranch branch = new TwigBranch();
        IReadOnlyList<TwigNode> all = branch.AllChildren;
        IReadOnlyList<TwigNode> children = branch.Children(Slot.Children);
        branch.Add(Slot.Children, new TwigLeaf("a"));
        Assert.That((Names(all), Names(children)), Is.EqualTo(("a", "a")));
    }

    [Test]
    public void AChildThatCantGoThere_IsRefused_AndNothingChanges()
    {
        TwigBranch branch = Filled();
        TwigBranch inner = new TwigBranch();
        branch.Add(Slot.Children, inner);
        TwigLeafBranch narrowed = new TwigLeafBranch();
        Assert.That(() => branch.Add(TwigBranch.Tip, new TwigLeaf("second")), Throws.InvalidOperationException.With.Message.Contains("full"));
        Assert.That(() => new TwigBranch().Add(TwigBranch.Tip, new TwigBranch()), Throws.InvalidOperationException.With.Message.Contains("accepts TwigLeaf"));
        Assert.That(() => narrowed.Add(Slot.Children, new TwigBranch()), Throws.InvalidOperationException.With.Message.Contains("accepts TwigLeaf"));
        Assert.That(() => branch.Add(Slot.Many("bark"), new TwigLeaf("d")), Throws.InvalidOperationException.With.Message.Contains("no slot 'bark'"));
        Assert.That(() => new TwigLeaf("leaf").Add(Slot.Children, new TwigLeaf("d")), Throws.InvalidOperationException.With.Message.Contains("takes no children"));
        Assert.That(() => inner.Add(Slot.Children, branch), Throws.InvalidOperationException.With.Message.Contains("own subtree"));
        Assert.That(() => inner.Add(Slot.Children, inner), Throws.InvalidOperationException.With.Message.Contains("own subtree"));
        Assert.That(() => inner.Add(Slot.Children, branch.AllChildren[0]), Throws.InvalidOperationException.With.Message.Contains("already has a parent"));
        Assert.That(() => branch.Insert(Slot.Children, 5, new TwigLeaf("d")), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => branch.MoveTo(inner, 4), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => inner.Remove(branch.AllChildren[0]), Throws.InvalidOperationException.With.Message.Contains("isn't a child"));
        Assert.That(() => branch.Child(Slot.Children), Throws.InvalidOperationException.With.Message.Contains("many"));
        Assert.That(Names(branch.AllChildren), Is.EqualTo("tip a b c branch"));
        Assert.That(inner.AllChildren, Is.Empty);
    }

    [Test]
    public void Slots_AreWorkedOutOnce_AndDeclaredWrongAreRefused()
    {
        TwigBranch branch = Filled();
        Assert.That(branch.Slots.Select(slot => (slot.Slot.Name, slot.Accepts)), Is.EqualTo(new[] { ("tip", typeof(TwigLeaf)), ("children", typeof(TwigNode)) }));
        Assert.That(branch.Slots, Is.SameAs(branch.Slots));
        Assert.That(branch.Declarations, Is.EqualTo(1));
        Assert.That(() => new TwigSelfSeeking().Slots, Throws.InvalidOperationException.With.Message.Contains("DeclareSlots"));
        Assert.That(() => new TwigDoubled().Slots, Throws.InvalidOperationException.With.Message.Contains("twice"));
        Assert.That(() => new TwigWidened().Slots, Throws.InvalidOperationException.With.Message.Contains("widen"));
    }

    [Test]
    public void ARestoredNode_SortsItsChildrenBackIntoTheirSlots()
    {
        TwigBranch branch = Filled();
        TwigBranch copy = new TwigBranch();
        copy.Add(Slot.Children, new TwigLeaf("built by its constructor"));
        copy.TakeStructureOf(branch);
        Assert.That(Names(copy.AllChildren), Is.EqualTo("tip a b c"));
        Assert.That((Names(copy.Children(TwigBranch.Tip)), Names(copy.Children(Slot.Children))), Is.EqualTo(("tip", "a b c")));
    }
}
