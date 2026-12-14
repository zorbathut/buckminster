using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

/// <summary>What a layout sees while measuring: its node's children, as measure-only proxies, and the node's inherited values.</summary>
public readonly struct MeasureContext
{
    private readonly Node node;

    internal MeasureContext(Node node)
    {
        this.node = node;
    }

    /// <summary>The children in <paramref name="slot"/>, one of the layout's own slots.</summary>
    public LayoutChildren Children(NodeSlot slot)
    {
        return new LayoutChildren(node.ChildList(slot), null);
    }

    /// <summary>The measuring node's own width rule.</summary>
    public SizeSpec Width
    {
        get
        {
            return node.Width;
        }
    }

    /// <summary>The measuring node's own height rule.</summary>
    public SizeSpec Height
    {
        get
        {
            return node.Height;
        }
    }

    /// <summary>The measuring node's value of an inherited property, which must be measure-class: a change to any other kind wouldn't remeasure the nodes that read it.</summary>
    public T GetInherited<T>(InheritedProperty<T> property)
    {
        if (property.Invalidation != Invalidation.Measure)
        {
            throw new InvalidOperationException($"UI layout: {property.Name} isn't measure-class, so measure can't depend on it.");
        }
        return node.GetInherited(property);
    }
}

/// <summary>What a layout works with while arranging: its children, which it must each place or skip exactly once, and the means to realize and release children of its own.</summary>
public sealed class ArrangeContext
{
    private readonly Node node;
    private readonly Dictionary<Node, ChildRect?> decisions = new Dictionary<Node, ChildRect?>();
    private readonly HashSet<Node> fresh = new HashSet<Node>();
    private bool closed;

    internal readonly record struct ChildRect(float InlineStart, float BlockStart, float Width, float Height, bool Exact);

    internal ArrangeContext(Node node)
    {
        this.node = node;
    }

    /// <summary>The arranging node's id, for diagnostics.</summary>
    public NodeId NodeId
    {
        get
        {
            return node.Id;
        }
    }

    internal Node Node
    {
        get
        {
            return node;
        }
    }

    /// <summary>The children in <paramref name="slot"/>, one of the layout's own slots, including any this layout realized there.</summary>
    public LayoutChildren Children(NodeSlot slot)
    {
        return new LayoutChildren(node.ChildList(slot), this);
    }

    /// <summary>The arranging node's value of an inherited property.</summary>
    public T GetInherited<T>(InheritedProperty<T> property)
    {
        return node.GetInherited(property);
    }

    /// <summary>The tree this layout belongs to, for creating nodes to realize.</summary>
    public UiRoot Root
    {
        get
        {
            return node.Root;
        }
    }

    /// <summary>Adds <paramref name="child"/>, a detached node of the same tree, to <paramref name="slot"/>, one of the layout's own slots that holds a list, as a child owned by this layout, and returns its proxy. It and its subtree may be configured freely until this arrange ends, and it must be placed or skipped like any child. Realizing doesn't change the arranging node's measured size, so a layout that realizes children must measure independently of them.</summary>
    public LayoutChild Realize(NodeSlot slot, Node child)
    {
        CheckOpen();
        node.AttachRealized(slot, child);
        fresh.Add(child);
        return new LayoutChild(child, this);
    }

    /// <summary>Repaints the arranging node: for a layout whose own <see cref="Layout.Paint"/> draws what this arrange decided (a scroll view's bar appearing as its content grows), which would otherwise stay as last painted while the node's size doesn't change. Arrange is the one place a layout can mark this, as its properties' setters are refused during it.</summary>
    public void Repaint()
    {
        CheckOpen();
        node.ArrangeRepaints();
    }

    /// <summary>Removes a child this layout realized. Children added through the tree API can't be released.</summary>
    public void Release(Node child)
    {
        CheckOpen();
        node.DetachRealized(child);
        decisions.Remove(child);
        fresh.Remove(child);
    }

    internal void Close()
    {
        closed = true;
    }

    private void CheckOpen()
    {
        if (closed)
        {
            throw new InvalidOperationException($"UI layout: node {node.Id}'s arrange context was used after its arrange ended.");
        }
    }

    internal void Decide(Node child, ChildRect? placement)
    {
        CheckOpen();
        if (child.Parent != node)
        {
            throw new InvalidOperationException($"UI layout: node {node.Id} tried to place node {child.Id}, which isn't its child.");
        }
        if (!decisions.TryAdd(child, placement))
        {
            throw new InvalidOperationException($"UI layout: node {node.Id} placed or skipped child {child.Id} twice.");
        }
    }

    internal ChildRect? DecisionFor(Node child)
    {
        if (!decisions.TryGetValue(child, out ChildRect? placement))
        {
            throw new InvalidOperationException($"UI layout: node {node.Id}'s layout ({node.LayoutTypeName}) neither placed nor skipped child {child.Id}.");
        }
        return placement;
    }

    internal bool IsFresh(Node target)
    {
        for (Node? walk = target; walk != null && walk != node; walk = walk.Parent)
        {
            if (fresh.Contains(walk))
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>The children in one of a layout's slots, in order, as the layout's proxies.</summary>
public readonly struct LayoutChildren
{
    private readonly List<Node> nodes;
    private readonly ArrangeContext? arrange;

    internal LayoutChildren(List<Node> nodes, ArrangeContext? arrange)
    {
        this.nodes = nodes;
        this.arrange = arrange;
    }

    /// <summary>The number of children in the slot.</summary>
    public int Count
    {
        get
        {
            return nodes.Count;
        }
    }

    /// <summary>The child at <paramref name="index"/>.</summary>
    public LayoutChild this[int index]
    {
        get
        {
            return new LayoutChild(nodes[index], arrange);
        }
    }
}

/// <summary>A layout's handle on one child: its layout parameters, its measurements, and, while arranging, where it goes.</summary>
public readonly struct LayoutChild
{
    private readonly Node node;
    private readonly ArrangeContext? arrange;

    internal LayoutChild(Node node, ArrangeContext? arrange)
    {
        this.node = node;
        this.arrange = arrange;
    }

    /// <summary>The child's id.</summary>
    public NodeId Id
    {
        get
        {
            return node.Id;
        }
    }

    /// <summary>Whether this proxy is for <paramref name="other"/>, for layouts whose per-child parameters refer to sibling nodes.</summary>
    public bool Is(Node other)
    {
        return node == other;
    }

    /// <summary>The child's parameters (<see cref="Node.LayoutParams"/>), which must be a <typeparamref name="T"/>.</summary>
    public T Params<T>() where T : class, ILayoutParams
    {
        if (node.LayoutParams is T parameters)
        {
            return parameters;
        }
        throw new InvalidOperationException($"UI layout: node {node.Id} carries {(node.LayoutParams == null ? "no parameters" : "a " + node.LayoutParams.GetType().Name)}, but its parent's layout needs a {typeof(T).Name}.");
    }

    /// <summary>The child's parameters if it carries a <typeparamref name="T"/>, or null if it carries none.</summary>
    public T? ParamsOrNull<T>() where T : class, ILayoutParams
    {
        if (node.LayoutParams == null)
        {
            return null;
        }
        return Params<T>();
    }

    /// <summary>The child's width rule, in the child's own units: a fixed value is scaled by its <see cref="Node.Zoom"/> in what the measures return.</summary>
    public SizeSpec Width
    {
        get
        {
            return node.Width;
        }
    }

    /// <summary>The child's height rule, in the child's own units: a fixed value is scaled by its <see cref="Node.Zoom"/> in what the measures return.</summary>
    public SizeSpec Height
    {
        get
        {
            return node.Height;
        }
    }

    /// <summary>The child's measured width, padding and min/max included.</summary>
    public Extent MeasureWidth()
    {
        return node.MeasureWidthOuter();
    }

    /// <summary>The child's measured height at outer width <paramref name="width"/>.</summary>
    public ExtentHeight MeasureHeight(float width)
    {
        return node.MeasureHeightOuter(width);
    }

    /// <summary>The width the child takes in a space <paramref name="spaceWidth"/> wide: the space clamped to its measure if it grows, otherwise its natural width capped by the space but never below its minimum.</summary>
    public float WidthIn(float spaceWidth)
    {
        return node.WidthIn(spaceWidth);
    }

    /// <summary>The child's width as an item competing for space.</summary>
    public DistributionItem WidthItem()
    {
        Extent extent = node.MeasureWidthOuter();
        return new DistributionItem(extent.Min, extent.Natural, node.EffectiveMax(Axis.Horizontal), GrowWeight(node.Width));
    }

    /// <summary>The child's height at outer width <paramref name="width"/>, as an item competing for space.</summary>
    public DistributionItem HeightItem(float width)
    {
        ExtentHeight extent = node.MeasureHeightOuter(width);
        return new DistributionItem(extent.Min, extent.Natural, node.EffectiveMax(Axis.Vertical), GrowWeight(node.Height));
    }

    /// <summary>Gives the child a rectangle. The framework sizes the child within it (filling it on an axis where the child grows, otherwise at its natural size capped by the rectangle) and aligns it by its own alignment.</summary>
    public void Place(float inlineStart, float blockStart, float width, float height)
    {
        Arranging().Decide(node, new ArrangeContext.ChildRect(inlineStart, blockStart, width, height, false));
    }

    /// <summary>Gives the child exactly this rectangle, ignoring its size rule and alignment. For layouts that compute sizes themselves, such as <see cref="LayoutPin"/>.</summary>
    public void PlaceExact(float inlineStart, float blockStart, float width, float height)
    {
        Arranging().Decide(node, new ArrangeContext.ChildRect(inlineStart, blockStart, width, height, true));
    }

    /// <summary>Leaves the child unplaced this pass: it isn't shown and has no current rectangle.</summary>
    public void Skip()
    {
        Arranging().Decide(node, null);
    }

    private ArrangeContext Arranging()
    {
        if (arrange == null)
        {
            throw new InvalidOperationException($"UI layout: node {node.Id} can only be placed while its parent arranges, not while it measures.");
        }
        return arrange;
    }

    private static float GrowWeight(SizeSpec spec)
    {
        if (spec.Kind == SizeKind.Grow)
        {
            return spec.Value;
        }
        return 0;
    }
}
