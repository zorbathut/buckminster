using System;

namespace Buckminster.Ui;

/// <summary>A named place for children that a layout declares (<see cref="Layout.Slots"/>), holding one child or a list. Each child of a node sits in one of its layout's slots, and a child a slot can't take is refused when it is added. Slots are the same slot when their names are, ordinally, so a node whose layout is swapped for another with a slot of the same name keeps the children there, and data can name a slot; <see cref="Items"/> and <see cref="Content"/> are the names the engine's layouts use.</summary>
public sealed class NodeSlot : IEquatable<NodeSlot>
{
    private readonly int hash;

    private NodeSlot(string name, bool many)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
        Many = many;
        hash = StringComparer.Ordinal.GetHashCode(name);
    }

    /// <summary>A slot named <paramref name="name"/> holding at most one child.</summary>
    public static NodeSlot Single(string name)
    {
        return new NodeSlot(name, false);
    }

    /// <summary>A slot named <paramref name="name"/> holding a list of children.</summary>
    public static NodeSlot List(string name)
    {
        return new NodeSlot(name, true);
    }

    /// <summary>The slot's name, unique among its layout's slots.</summary>
    public string Name { get; }

    /// <summary>Whether the slot holds a list of children rather than at most one. Slots named alike may differ in this, so it is the declaring layout's: ask a node's own slot (<see cref="Node.Slots"/>, <see cref="Node.ParentSlot"/>).</summary>
    public bool Many { get; }

    /// <summary>The list of children a stack, flow, grid or pin container places.</summary>
    public static NodeSlot Items { get; } = List("Items");

    /// <summary>The one child a scroll view scrolls, or a check box or radio button shows as its label.</summary>
    public static NodeSlot Content { get; } = Single("Content");

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> are the same slot: both null, or named alike.</summary>
    public static bool operator ==(NodeSlot? a, NodeSlot? b)
    {
        return a is null ? b is null : a.Equals(b);
    }

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> are different slots.</summary>
    public static bool operator !=(NodeSlot? a, NodeSlot? b)
    {
        return !(a == b);
    }

    /// <summary>Whether <paramref name="other"/> is named alike, which makes it the same slot whether or not it holds a list.</summary>
    public bool Equals(NodeSlot? other)
    {
        return other is not null && string.Equals(Name, other.Name, StringComparison.Ordinal);
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj)
    {
        return obj is NodeSlot other && Equals(other);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        return hash;
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        return Name;
    }
}
