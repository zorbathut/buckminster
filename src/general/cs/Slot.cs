using System;
using System.Collections.Generic;

namespace Buckminster;

/// <summary>A named place for a node's children, holding one child or a list. A kind of node declares the slots it has (<see cref="NodeBase{TNode}.DeclareSlots"/>), and a child a slot can't take is refused when it's added. Slots are the same slot when their names are, ordinally; <see cref="Children"/> and <see cref="Content"/> are the names the engine's kinds use.</summary>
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

    /// <summary>The list of children a plain container holds.</summary>
    public static Slot Children { get; } = Many("children");

    /// <summary>The one child a kind shows as its content: what a scroll view scrolls, a check box's label.</summary>
    public static Slot Content { get; } = One("content");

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
        return ReferenceEquals(this, other) || (other is not null && string.Equals(Name, other.Name, StringComparison.Ordinal));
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

/// <summary>The slots a kind declares (<see cref="NodeBase{TNode}.DeclareSlots"/>), in order: the order a node's children are walked in, slot by slot. A subclass adds slots or narrows inherited ones, never widens them.</summary>
public sealed class SlotDeclarations<TNode> where TNode : class
{
    private readonly List<SlotDeclaration> slots = new List<SlotDeclaration>();

    /// <summary>The slots declared so far.</summary>
    public IReadOnlyList<SlotDeclaration> All
    {
        get
        {
            return slots;
        }
    }

    /// <summary>Declares <paramref name="slot"/>, accepting children of type <typeparamref name="T"/>.</summary>
    public void Declare<T>(Slot slot) where T : TNode
    {
        if (Find(slot) != null)
        {
            throw new InvalidOperationException($"slot '{slot}' is declared twice; a subclass narrows an inherited slot with Narrow");
        }
        slots.Add(new SlotDeclaration(slot, typeof(T)));
    }

    /// <summary>Narrows the inherited <paramref name="slot"/> to accept only <typeparamref name="T"/>, which must derive from what it accepted.</summary>
    public void Narrow<T>(Slot slot) where T : TNode
    {
        SlotDeclaration declaration = Find(slot) ?? throw new InvalidOperationException($"slot '{slot}' can't be narrowed: no base kind declares it");
        if (!declaration.Accepts.IsAssignableFrom(typeof(T)))
        {
            throw new InvalidOperationException($"slot '{slot}' accepts {declaration.Accepts.Name}; narrowing it to {typeof(T).Name}, which isn't one, would widen it");
        }
        declaration.Accepts = typeof(T);
    }

    private SlotDeclaration? Find(Slot slot)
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
}
