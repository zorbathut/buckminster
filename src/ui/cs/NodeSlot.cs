using System;

namespace Buckminster.Ui;

/// <summary>A named place for children that a layout declares (<see cref="Layout.Slots"/>), holding one child or a list. Each child of a node sits in one of its layout's slots, and a child a slot can't take is refused when it is added. Slots are told apart by identity; the name is for diagnostics and tools. Layouts of the same shape share <see cref="Items"/> or <see cref="Content"/>, so a node whose layout is swapped for another of the same shape keeps its children.</summary>
public sealed class NodeSlot
{
    private NodeSlot(string name, bool many)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
        Many = many;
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

    /// <summary>Whether the slot holds a list of children rather than at most one.</summary>
    public bool Many { get; }

    /// <summary>The list of children a stack, flow, grid or pin container places.</summary>
    public static NodeSlot Items { get; } = List("Items");

    /// <summary>The one child a scroll view scrolls, or a check box or radio button shows as its label.</summary>
    public static NodeSlot Content { get; } = Single("Content");

    /// <inheritdoc/>
    public override string ToString()
    {
        return Name;
    }
}
