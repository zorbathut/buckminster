using System;
using System.Collections.Generic;

namespace Buckminster.Scene;

/// <summary>A named place for a node's children, holding one child or a list. A kind declares the slots it has (<see cref="Node.DeclareSlots"/>), and a child a slot can't take is refused when it's added. Slots are the same slot when their names are, ordinally; <see cref="Children"/> is the name the engine's kinds use.</summary>
public sealed class Slot : IEquatable<Slot>
{
    private Slot(string name, bool many)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
        IsMany = many;
    }

    /// <summary>A slot named <paramref name="name"/> holding at most one child.</summary>
    public static Slot One(string name)
    {
        return new Slot(name, false);
    }

    /// <summary>A slot named <paramref name="name"/> holding any number of children, in order.</summary>
    public static Slot Many(string name)
    {
        return new Slot(name, true);
    }

    /// <summary>The list of children <see cref="Group"/> and <see cref="Node2D"/> hold.</summary>
    public static Slot Children { get; } = Many("children");

    /// <summary>The slot's name, unique among its kind's slots.</summary>
    public string Name { get; }

    /// <summary>Whether the slot holds any number of children rather than at most one.</summary>
    public bool IsMany { get; }

    public static bool operator ==(Slot? a, Slot? b)
    {
        return a is null ? b is null : a.Equals(b);
    }

    public static bool operator !=(Slot? a, Slot? b)
    {
        return !(a == b);
    }

    public bool Equals(Slot? other)
    {
        return other is not null && string.Equals(Name, other.Name, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj)
    {
        return obj is Slot other && Equals(other);
    }

    public override int GetHashCode()
    {
        return StringComparer.Ordinal.GetHashCode(Name);
    }

    public override string ToString()
    {
        return Name;
    }
}

/// <summary>One of a kind's declared slots and the type of child it accepts.</summary>
public sealed class SlotDeclaration
{
    internal SlotDeclaration(Slot slot, Type accepts)
    {
        Slot = slot;
        Accepts = accepts;
    }

    /// <summary>The slot.</summary>
    public Slot Slot { get; }

    /// <summary>The type a child must be to go in the slot.</summary>
    public Type Accepts { get; internal set; }
}

/// <summary>The slots a kind declares (<see cref="Node.DeclareSlots"/>), in order: the order a node's children tick and traverse in, slot by slot. A subclass adds slots or narrows inherited ones, never widens them.</summary>
public sealed class SlotDeclarations
{
    private readonly List<SlotDeclaration> slots = new List<SlotDeclaration>();
    private readonly NodeSpace space;

    internal SlotDeclarations(NodeSpace space)
    {
        this.space = space;
    }

    internal IReadOnlyList<SlotDeclaration> All
    {
        get
        {
            return slots;
        }
    }

    /// <summary>Declares <paramref name="slot"/>, accepting children of type <typeparamref name="T"/>.</summary>
    public void Declare<T>(Slot slot) where T : Node
    {
        if (Find(slot) != null)
        {
            throw new InvalidOperationException($"slot '{slot}' is declared twice; a subclass narrows an inherited slot with Narrow");
        }
        CheckSpace(slot, typeof(T));
        slots.Add(new SlotDeclaration(slot, typeof(T)));
    }

    /// <summary>Narrows the inherited <paramref name="slot"/> to accept only <typeparamref name="T"/>, which must derive from what it accepted.</summary>
    public void Narrow<T>(Slot slot) where T : Node
    {
        SlotDeclaration declaration = Find(slot) ?? throw new InvalidOperationException($"slot '{slot}' can't be narrowed: no base kind declares it");
        if (!declaration.Accepts.IsAssignableFrom(typeof(T)))
        {
            throw new InvalidOperationException($"slot '{slot}' accepts {declaration.Accepts.Name}; narrowing it to {typeof(T).Name}, which isn't one, would widen it");
        }
        CheckSpace(slot, typeof(T));
        declaration.Accepts = typeof(T);
    }

    internal SlotDeclaration? Find(Slot slot)
    {
        foreach (SlotDeclaration declaration in slots)
        {
            if (declaration.Slot == slot)
            {
                return declaration;
            }
        }
        return null;
    }

    private void CheckSpace(Slot slot, Type accepts)
    {
        NodeSpace accepted = NodeSpaces.Of(accepts);
        if (accepted != NodeSpace.None && accepted != space)
        {
            throw new InvalidOperationException($"slot '{slot}' accepts {accepts.Name}, which is placed in {accepted} space, but its node is in {space}: a child lives in its parent's space");
        }
    }
}

// The space a kind places its node in. A spatial node's children are in its space or none, so a transform always composes up to the root of its space.
internal enum NodeSpace
{
    None,
    TwoD,
}

internal static class NodeSpaces
{
    // The one place a kind's space is read from its type.
    public static NodeSpace Of(Type kind)
    {
        return typeof(Node2D).IsAssignableFrom(kind) ? NodeSpace.TwoD : NodeSpace.None;
    }
}

// One slot's children as a node stores them: recorded state, in declaration order. The list is shared (every node is: a parent's list and its children's parent fields reach the same objects), and Dec reads a shared field only into null, so the list has no initializer.
internal sealed class SlotChildren : Dec.IRecordable
{
    public string Name = "";
    public List<Node>? Nodes;

    public static SlotChildren Empty(string name)
    {
        return new SlotChildren { Name = name, Nodes = new List<Node>() };
    }

    public void Record(Dec.Recorder recorder)
    {
        recorder.Record(ref Name, "Name");
        recorder.Shared().Record(ref Nodes, "Nodes");
    }
}
