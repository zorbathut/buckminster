using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

/// <summary>A node's layout strategy: how it measures itself from its children and where it places them. Widths never depend on heights: a parent asks for a width first, then for the height at the width it chose. A layout instance belongs to at most one node.</summary>
/// <remarks><para>The framework around every call adds the node's padding, applies its size rule and min/max, mirrors placements for right-to-left content, and caches results; a layout deals in content sizes only.</para>
/// <para>Measure is pure: it reads the node's own state and its children's measurements and changes nothing, and the framework refuses any change made during it. Arrange must place or skip every child exactly once. It may change its children's non-measure properties, and may realize and release children of its own through <see cref="ArrangeContext"/>; any other change is refused. A layout that fails (a refused change, or any exception) is reported, and its node keeps its last good size with its children unplaced until it is next invalidated, while the rest of the tree lays out normally.</para>
/// <para>Paint (<see cref="Paint"/>) runs after layout and, like measure, changes nothing.</para>
/// <para>A layout's settable properties go through <see cref="Set{T}"/> or <see cref="Change"/>, so a change is checked against the rules above before it applies, and marks the node.</para></remarks>
public abstract class Layout
{
    internal UiNode? Owner { get; set; }

    /// <summary>The type of per-child parameters this layout reads from its children (<see cref="UiNode.LayoutParams"/>), or null if it reads none. A child carrying parameters of any other type is refused when they are set or it is added, so this must not change while the layout is on a node, and nor may what <see cref="ValidateChildParams"/> accepts.</summary>
    public abstract Type? ParamsType { get; }

    /// <summary>The slots its node keeps children in (<see cref="UiNode.ChildrenIn"/>), in the order they paint and navigate; none, the default, for a layout that takes no children. Read once, when the layout is set on its node, so it must not change; names must be unique.</summary>
    public virtual IReadOnlyList<Slot> Slots
    {
        get
        {
            return Array.Empty<Slot>();
        }
    }

    /// <summary>Whether this layout's measured size never depends on its children. If so, changes below the node stop there instead of remeasuring its ancestors.</summary>
    public virtual bool MeasuresWithoutChildren
    {
        get
        {
            return false;
        }
    }

    /// <summary>The content's minimum and natural width.</summary>
    public abstract Extent MeasureWidth(MeasureContext context);

    /// <summary>The content's minimum and natural height at content width <paramref name="width"/>.</summary>
    public abstract ExtentHeight MeasureHeight(MeasureContext context, float width);

    /// <summary>Places every child within a content box of <paramref name="size"/>, in logical coordinates (inline start, block start).</summary>
    public abstract void Arrange(ArrangeContext context, Vector2F size);

    /// <summary>Whether the node's children are clipped to its rectangle when drawn, whatever <see cref="UiNode.ClipChildren"/> says. Scroll viewports clip.</summary>
    public virtual bool ClipsChildren
    {
        get
        {
            return false;
        }
    }

    /// <summary>Whether what the layout paints itself (<see cref="Paint"/>) is clipped to the node's rectangle when drawn: a single-line text field scrolling its text. Default false. Children are clipped by <see cref="ClipsChildren"/> instead.</summary>
    public virtual bool ClipsContent
    {
        get
        {
            return false;
        }
    }

    /// <summary>The layout's own input behaviour (a scroll view's wheel and drag), which runs before the node's <see cref="UiNode.Behaviors"/>; null for none, the default. Read once, when the layout is set on its node.</summary>
    public virtual InputBehavior? Behavior
    {
        get
        {
            return null;
        }
    }

    /// <summary>Brings <paramref name="rect"/> (in this node's logical coordinates, from its top-left) into view, when focus moves to something inside it: a scroll view scrolls. Returns how far the content moved, so enclosing layouts reveal where it will be. The default does nothing.</summary>
    public virtual Vector2F Reveal(Rect2F rect)
    {
        return Vector2F.Zero;
    }

    /// <summary>What the node is to assistive tech, from what the layout knows (a text's text, a field's value and selection), read each time the semantics tree is built; the node's own <see cref="UiNode.Semantics"/> overrides it field by field. Null, the default, for nothing. Like measure it must change nothing.</summary>
    public virtual Semantics? Describe()
    {
        return null;
    }

    /// <summary>Whether a pointer at <paramref name="point"/> hits the node itself, in the coordinates <see cref="Paint"/> draws in (physical, from the content box's top-left), for a layout whose node passes hits through to its children (<see cref="HitMode.Children"/>) but paints something of its own that takes input: a scroll view's bar. Asked only where no child is hit. Like measure it must change nothing. The default hits nothing.</summary>
    public virtual bool HitsContent(Vector2F point)
    {
        return false;
    }

    /// <summary>Paints the node's content, such as an image or text, into <paramref name="context"/>, within a content box of <paramref name="size"/> whose top-left is (0, 0). Coordinates are physical (x rightward) whatever the content's direction. Runs after layout, only when the node needs repainting; like measure it must change nothing. The default paints nothing.</summary>
    public virtual void Paint(PaintContext context, Vector2F size)
    {
    }

    /// <summary>Checks <paramref name="child"/>'s parameters when they are set on an attached child, when a child carrying some is attached, and when this layout is about to be set on a node that has children (before it is the node's, so it mustn't rely on its node then); throw to refuse it. The default accepts anything.</summary>
    protected internal virtual void ValidateChildParams(UiNode child, ILayoutParams parameters)
    {
    }

    /// <summary>Sets a property backing field: nothing happens if the value is equal; otherwise the change is checked, applied, and marks the node with <paramref name="invalidation"/>. <paramref name="property"/> names it in errors. Returns whether it changed, for a setter with more to do (a cache to drop).</summary>
    protected bool Set<T>(ref T field, T value, Invalidation invalidation, string property)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }
        Owner?.LayoutPropertyChecking(property, invalidation);
        field = value;
        Owner?.LayoutPropertyChanged(invalidation);
        return true;
    }

    /// <summary>For changes <see cref="Set{T}"/> can't express: checks the change, runs <paramref name="apply"/>, and marks the node with <paramref name="invalidation"/>. The caller skips equal values itself, outside any method building <paramref name="apply"/>'s closure, which C# allocates on entry to that method, equal value or not.</summary>
    protected void Change(string property, Invalidation invalidation, Action apply)
    {
        Owner?.LayoutPropertyChecking(property, invalidation);
        apply();
        Owner?.LayoutPropertyChanged(invalidation);
    }
}

/// <summary>Marks a type as per-child parameters for a particular container, carried on the child as <see cref="UiNode.LayoutParams"/>. Parameters are compared by value, so they should be immutable records.</summary>
public interface ILayoutParams
{
}

/// <summary>A value that a node takes from its nearest ancestor that sets it, such as <see cref="UiNode.Direction"/>; popup content inherits through its owner. Changing it marks every node that inherits it with <see cref="Invalidation"/>.</summary>
public sealed class InheritedProperty<T>
{
    /// <summary>Declares an inherited value: <paramref name="name"/> appears in errors, <paramref name="defaultValue"/> applies where no ancestor sets it.</summary>
    public InheritedProperty(string name, T defaultValue, Invalidation invalidation)
    {
        Name = name;
        DefaultValue = defaultValue;
        Invalidation = invalidation;
    }

    /// <summary>The name used in errors.</summary>
    public string Name { get; }

    /// <summary>The value where no ancestor sets one.</summary>
    public T DefaultValue { get; }

    /// <summary>What a change makes stale on the nodes that inherit it. Only measure-class values can be read while measuring.</summary>
    public Invalidation Invalidation { get; }
}
