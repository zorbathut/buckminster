using System;
using System.Collections;
using System.Collections.Generic;

namespace Buckminster;

/// <summary>A node's children, all of them or one slot's, in order: a live view, which shows them as they are now. Walking it with foreach allocates nothing, and throws once a child is added, moved, removed or destroyed on the way (by index, one would be skipped or seen twice), so a loop that does that walks a copy (<see cref="ToArray"/>).</summary>
public readonly struct NodeChildren<TNode> : IReadOnlyList<TNode> where TNode : NodeBase<TNode>
{
    // What a node that never had a child shows; never added to.
    private static readonly List<TNode> none = new List<TNode>();
    private readonly NodeBase<TNode> node;
    // One slot's children, or null for all of the node's, whose list it makes only once it has one.
    private readonly List<TNode>? slot;

    internal NodeChildren(NodeBase<TNode> node, List<TNode>? slot)
    {
        this.node = node;
        this.slot = slot;
    }

    private List<TNode> Nodes
    {
        get
        {
            return slot ?? node.ChildList ?? none;
        }
    }

    /// <summary>How many there are.</summary>
    public int Count
    {
        get
        {
            return Nodes.Count;
        }
    }

    /// <summary>The child at <paramref name="index"/>.</summary>
    public TNode this[int index]
    {
        get
        {
            return Nodes[index];
        }
    }

    /// <summary>A copy, which stays as it is.</summary>
    public TNode[] ToArray()
    {
        return Nodes.ToArray();
    }

    /// <summary>A copy, as a list.</summary>
    public List<TNode> ToList()
    {
        return new List<TNode>(Nodes);
    }

    /// <summary>What foreach walks it with.</summary>
    public List<TNode>.Enumerator GetEnumerator()
    {
        return Nodes.GetEnumerator();
    }

    IEnumerator<TNode> IEnumerable<TNode>.GetEnumerator()
    {
        return Nodes.GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return Nodes.GetEnumerator();
    }
}

/// <summary>What a tree's own node type changes a node's structure through (<see cref="NodeBase{TNode}"/>). Only that type's constructor is given it, and keeps it private, so a kind of node can't go round what the tree does as a node comes and goes.</summary>
public readonly struct NodeLinks<TNode> where TNode : NodeBase<TNode>
{
    private readonly NodeBase<TNode> node;

    internal NodeLinks(NodeBase<TNode> node)
    {
        this.node = node;
    }

    /// <summary>Puts <paramref name="child"/>, which has no parent and which <see cref="NodeBase{TNode}.CheckChild"/> let through, at <paramref name="index"/> among the children in <paramref name="slot"/>.</summary>
    public void Link(Slot slot, int index, TNode child)
    {
        node.Link(slot, index, child);
    }

    /// <summary>Moves <paramref name="child"/> to <paramref name="index"/> among the children in its slot.</summary>
    public void Reorder(TNode child, int index)
    {
        node.Reorder(child, index);
    }

    /// <summary>Takes <paramref name="child"/> out, leaving it with no parent.</summary>
    public void Unlink(TNode child)
    {
        node.Unlink(child);
    }

    /// <summary>Replaces the node's structure with one written out earlier (<see cref="NodeBase{TNode}.Parent"/>, <see cref="NodeBase{TNode}.ParentSlot"/>, and a list holding <see cref="NodeBase{TNode}.AllChildren"/> in order, which the node keeps). Each node of the tree restores its own; the children may still be waiting for theirs, since nothing is read from them until the node's slots are next needed.</summary>
    public void Restore(TNode? parent, Slot? parentSlot, List<TNode>? children)
    {
        node.Restore(parent, parentSlot, children);
    }
}

/// <summary>What every hierarchical node in the engine shares, whatever kind of tree it's in: a name, a parent, and children in the slots its kind declares (<see cref="DeclareSlots"/>), each refused where it can't go. <typeparamref name="TNode"/> is the tree's own node type, which builds adding, moving and removing on the <see cref="NodeLinks{TNode}"/> its constructor is given; a game derives from that type's kinds, never from this.</summary>
public abstract class NodeBase<TNode> where TNode : NodeBase<TNode>
{
    private string name = "";
    private TNode? parent;
    // The slot of the parent the node sits in: the parent's own declaration, or after a restore one named alike.
    private Slot? parentSlot;
    // Every child, slot after slot in declaration order: the whole of the node's structure, which the rest derives from. Null until the node has a child, since most never do.
    private List<TNode>? children;
    // Derived, and dropped by a restore: the declared slots, and each one's children, index for index.
    private SlotDeclaration[]? declared;
    private SlotChildren[]? bySlot;
    // Whether DeclareSlots is running, which can't ask for what it's there to say.
    private bool declaring;

    /// <summary>For a tree's node type: a node with no parent and no children, and in <paramref name="links"/> what changes that.</summary>
    protected NodeBase(out NodeLinks<TNode> links)
    {
        links = new NodeLinks<TNode>(this);
    }

    /// <summary>A free-text label for debugging: not unique, not identity.</summary>
    public string Name
    {
        get
        {
            return name;
        }
        set
        {
            name = value;
        }
    }

    /// <summary>The node it's a child of, or null.</summary>
    public TNode? Parent
    {
        get
        {
            return parent;
        }
    }

    /// <summary>The slot of its parent it sits in, or null without a parent.</summary>
    public Slot? ParentSlot
    {
        get
        {
            return parentSlot;
        }
    }

    /// <summary>The node's slots, as its kind declares them (<see cref="DeclareSlots"/>), worked out the first time they're needed and fixed from then on.</summary>
    public IReadOnlyList<SlotDeclaration> Slots
    {
        get
        {
            return Declared();
        }
    }

    /// <summary>Every child, each slot's in order, the slots in the order they're declared. A live view (<see cref="NodeChildren{TNode}"/>).</summary>
    public NodeChildren<TNode> AllChildren
    {
        get
        {
            return new NodeChildren<TNode>(this, null);
        }
    }

    internal List<TNode>? ChildList
    {
        get
        {
            return children;
        }
    }

    /// <summary>The children in <paramref name="slot"/>, in order. A live view (<see cref="NodeChildren{TNode}"/>).</summary>
    public NodeChildren<TNode> Children(Slot slot)
    {
        return new NodeChildren<TNode>(this, StoredIn(slot).Nodes);
    }

    /// <summary>The child in the one-child slot <paramref name="slot"/>, or null when it's empty.</summary>
    public TNode? Child(Slot slot)
    {
        SlotChildren stored = StoredIn(slot);
        if (stored.Slot.IsMany)
        {
            throw new InvalidOperationException($"slot '{slot}' of {this} holds many children; read it with Children");
        }
        return stored.Nodes.Count == 0 ? null : stored.Nodes[0];
    }

    /// <summary>The node's kind and name, as errors give it.</summary>
    public override string ToString()
    {
        return name.Length > 0 ? $"{KindName} '{name}'" : KindName;
    }

    /// <summary>The kind's name, as errors give it: a generic kind's without its arguments.</summary>
    protected string KindName
    {
        get
        {
            string kind = GetType().Name;
            int arity = kind.IndexOf('`');
            return arity < 0 ? kind : kind.Substring(0, arity);
        }
    }

    /// <summary>Declares the kind's child slots, in the order its children are walked. An override calls the base first, then declares or narrows slots. It runs once per node, the first time its slots are needed, which for a kind adding children in its constructor is before a subclass's own constructor has run: the slots of such a kind can't depend on its fields.</summary>
    protected virtual void DeclareSlots(SlotDeclarations<TNode> slots)
    {
    }

    // ---------- For the tree's own node type

    /// <summary>For a tree's node type: refuses a declared slot the tree has no use for. Runs once per slot as a node's slots are worked out.</summary>
    protected virtual void CheckSlot(SlotDeclaration declaration)
    {
    }

    /// <summary>For a tree's node type, or a kind with a rule of its own: refuses a <paramref name="child"/> that can't go in <paramref name="slot"/>, changing nothing. It must be asked before linking the child, and before unlinking one that's to be linked elsewhere. An override adds the tree's own rules.</summary>
    protected virtual void CheckChild(Slot slot, TNode child)
    {
        for (NodeBase<TNode>? ancestor = this; ancestor != null; ancestor = ancestor.parent)
        {
            if (ancestor == child)
            {
                throw new InvalidOperationException($"{child} can't go into its own subtree, under {this}");
            }
        }
        int index = IndexOf(slot);
        SlotDeclaration declaration = Declared()[index];
        if (!declaration.Accepts.IsInstanceOfType(child))
        {
            throw new InvalidOperationException($"slot '{slot}' of {this} accepts {declaration.Accepts.Name}, and {child} isn't one");
        }
        if (!declaration.Slot.IsMany && Stored()[index].Nodes.Count > 0)
        {
            throw new InvalidOperationException($"slot '{slot}' of {this} holds one child and is full");
        }
    }

    // What NodeLinks does, which documents each.
    internal void Link(Slot slot, int index, TNode child)
    {
        if (child.parent != null)
        {
            throw new InvalidOperationException($"{child} already has a parent, {child.parent}");
        }
        SlotChildren stored = StoredIn(slot);
        CheckIndex(stored, index, stored.Nodes.Count);
        children ??= new List<TNode>();
        children.Insert(OffsetOf(stored) + index, child);
        stored.Nodes.Insert(index, child);
        child.parent = (TNode)this;
        child.parentSlot = stored.Slot;
    }

    internal void Reorder(TNode child, int index)
    {
        SlotChildren stored = StoredWith(child);
        CheckIndex(stored, index, stored.Nodes.Count - 1);
        int from = stored.Nodes.IndexOf(child);
        int offset = OffsetOf(stored);
        stored.Nodes.RemoveAt(from);
        stored.Nodes.Insert(index, child);
        children!.RemoveAt(offset + from);
        children.Insert(offset + index, child);
    }

    internal void Unlink(TNode child)
    {
        SlotChildren stored = StoredWith(child);
        int index = stored.Nodes.IndexOf(child);
        children!.RemoveAt(OffsetOf(stored) + index);
        stored.Nodes.RemoveAt(index);
        child.parent = null;
        child.parentSlot = null;
    }

    internal void Restore(TNode? parent, Slot? parentSlot, List<TNode>? children)
    {
        this.parent = parent;
        this.parentSlot = parentSlot;
        this.children = children;
        declared = null;
        bySlot = null;
    }

    private SlotDeclaration[] Declared()
    {
        if (declared == null)
        {
            if (declaring)
            {
                throw new InvalidOperationException($"{this}'s DeclareSlots asked for the node's own slots or children, which wait on what it declares");
            }
            SlotDeclarations<TNode> declarations = new SlotDeclarations<TNode>();
            declaring = true;
            try
            {
                DeclareSlots(declarations);
            }
            finally
            {
                declaring = false;
            }
            SlotDeclaration[] all = new SlotDeclaration[declarations.All.Count];
            for (int index = 0; index < all.Length; ++index)
            {
                all[index] = declarations.All[index];
                CheckSlot(all[index]);
            }
            declared = all;
        }
        return declared;
    }

    // Each declared slot's children, sorted out of the restored children when a restore dropped them.
    private SlotChildren[] Stored()
    {
        if (bySlot == null)
        {
            SlotDeclaration[] slots = Declared();
            SlotChildren[] stored = new SlotChildren[slots.Length];
            for (int index = 0; index < slots.Length; ++index)
            {
                stored[index] = new SlotChildren(slots[index].Slot);
            }
            if (children != null)
            {
                foreach (TNode child in children)
                {
                    stored[IndexOf(child.parentSlot!)].Nodes.Add(child);
                }
            }
            bySlot = stored;
        }
        return bySlot;
    }

    private int IndexOf(Slot slot)
    {
        SlotDeclaration[] slots = Declared();
        for (int index = 0; index < slots.Length; ++index)
        {
            if (slots[index].Slot == slot)
            {
                return index;
            }
        }
        throw new InvalidOperationException(slots.Length == 0 ? $"{this} has no slot '{slot}': it takes no children" : $"{this} has no slot '{slot}'; it has {string.Join(", ", Array.ConvertAll(slots, declaration => $"'{declaration.Slot}'"))}");
    }

    private SlotChildren StoredIn(Slot slot)
    {
        return Stored()[IndexOf(slot)];
    }

    private SlotChildren StoredWith(TNode child)
    {
        if (child.parent != this)
        {
            throw new InvalidOperationException($"{child} isn't a child of {this}");
        }
        return StoredIn(child.parentSlot!);
    }

    // Where a slot's children start among all of them.
    private int OffsetOf(SlotChildren slot)
    {
        int offset = 0;
        foreach (SlotChildren before in Stored())
        {
            if (before == slot)
            {
                break;
            }
            offset += before.Nodes.Count;
        }
        return offset;
    }

    private void CheckIndex(SlotChildren stored, int index, int last)
    {
        if (index < 0 || index > last)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"slot '{stored.Slot}' of {this} has {stored.Nodes.Count} children");
        }
    }

    private sealed class SlotChildren
    {
        public SlotChildren(Slot slot)
        {
            Slot = slot;
            Nodes = new List<TNode>();
        }

        public Slot Slot { get; }

        public List<TNode> Nodes { get; }
    }
}
