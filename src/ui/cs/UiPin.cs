using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

/// <summary>One pin on one axis: the point at fraction <see cref="Mine"/> along the child (0 its start, 1 its end) sits at fraction <see cref="Theirs"/> along <see cref="Target"/>, plus <see cref="Offset"/>. A null target means the parent's content box. Fractions on the inline axis are logical, so they mirror in right-to-left content.</summary>
public readonly record struct Pin(float Mine, UiNode? Target, float Theirs, float Offset);

/// <summary>A child's pins within a <see cref="UiPin"/>: up to two per axis. Two pins on an axis fix the child's size on it; one pin positions it at its own size; none puts it at the start.</summary>
public sealed record ParamsPin : ILayoutParams
{
    /// <summary>Pins for the inline (<paramref name="inline"/>) and block (<paramref name="block"/>) axes, at most two each, at distinct <see cref="Pin.Mine"/> fractions.</summary>
    public ParamsPin(IReadOnlyList<Pin> inline, IReadOnlyList<Pin> block)
    {
        Inline = Array.AsReadOnly(Check(inline, nameof(inline)));
        Block = Array.AsReadOnly(Check(block, nameof(block)));
    }

    /// <summary>The inline-axis pins.</summary>
    public IReadOnlyList<Pin> Inline { get; }

    /// <summary>The block-axis pins.</summary>
    public IReadOnlyList<Pin> Block { get; }

    /// <summary>The pins on <paramref name="axis"/>.</summary>
    public IReadOnlyList<Pin> On(Axis axis)
    {
        return axis == Axis.Horizontal ? Inline : Block;
    }

    private static Pin[] Check(IReadOnlyList<Pin> pins, string name)
    {
        ArgumentNullException.ThrowIfNull(pins, name);
        if (pins.Count > 2)
        {
            throw new ArgumentException("Pin parameters take at most two pins per axis.", name);
        }
        foreach (Pin pin in pins)
        {
            if (!float.IsFinite(pin.Mine) || !float.IsFinite(pin.Theirs) || !float.IsFinite(pin.Offset))
            {
                throw new ArgumentException("Pin fractions and offsets must be finite.", name);
            }
        }
        if (pins.Count == 2 && pins[0].Mine == pins[1].Mine)
        {
            throw new ArgumentException("Two pins on one axis must pin different points of the child.", name);
        }
        Pin[] copy = new Pin[pins.Count];
        for (int i = 0; i < pins.Count; i++)
        {
            copy[i] = pins[i];
        }
        return copy;
    }

    /// <inheritdoc/>
    public bool Equals(ParamsPin? other)
    {
        if (other is null)
        {
            return false;
        }
        return Same(Inline, other.Inline) && Same(Block, other.Block);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        return HashCode.Combine(Inline.Count, Block.Count);
    }

    private static bool Same(IReadOnlyList<Pin> a, IReadOnlyList<Pin> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>Places children by pinning points on them to points on the parent or on siblings, WoW/Frames style. The container's own size never depends on its children, so it must not be <see cref="SizeSpec.Fit"/> on either axis. Pins targeting anything but the parent or a sibling, or closing a cycle, are refused when set; a pin left dangling later (its target removed) fails only the children that depend on it, with an error.</summary>
public class UiPin : UiNode
{
    /// <inheritdoc/>
    protected override Type? ParamsType
    {
        get
        {
            return typeof(ParamsPin);
        }
    }

    /// <inheritdoc/>
    protected override void DeclareSlots(SlotDeclarations<UiNode> slots)
    {
        base.DeclareSlots(slots);
        slots.Declare<UiNode>(Slot.Children);
    }

    /// <inheritdoc/>
    protected override bool MeasuresWithoutChildren
    {
        get
        {
            return true;
        }
    }

    /// <inheritdoc/>
    protected override Extent MeasureWidth(MeasureContext context)
    {
        if (context.Width.Kind == SizeKind.Fit)
        {
            throw new InvalidOperationException("a pin container's size can't come from its children; give it a Fixed or Grow width.");
        }
        return default;
    }

    /// <inheritdoc/>
    protected override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        if (context.Height.Kind == SizeKind.Fit)
        {
            throw new InvalidOperationException("a pin container's size can't come from its children; give it a Fixed or Grow height.");
        }
        return default;
    }

    /// <inheritdoc/>
    protected override void Arrange(ArrangeContext context, Vector2F size)
    {
        LayoutChildren children = context.Children(Slot.Children);
        int count = children.Count;
        Span[] inline = new Span[count];
        Span[] block = new Span[count];
        ResolveState[] state = new ResolveState[count];
        List<string> problems = new List<string>();
        for (int i = 0; i < count; i++)
        {
            Resolve(children, i, Axis.Horizontal, size.X, inline, inline, state, new List<int>(), problems);
        }
        ResolveState[] inlineState = (ResolveState[])state.Clone();
        Array.Clear(state);
        for (int i = 0; i < count; i++)
        {
            if (inlineState[i] == ResolveState.Failed)
            {
                state[i] = ResolveState.Failed;
            }
        }
        for (int i = 0; i < count; i++)
        {
            Resolve(children, i, Axis.Vertical, size.Y, block, inline, state, new List<int>(), problems);
        }
        for (int i = 0; i < count; i++)
        {
            LayoutChild child = children[i];
            if (state[i] == ResolveState.Failed)
            {
                child.Skip();
            }
            else
            {
                child.PlaceExact(inline[i].Start, block[i].Start, inline[i].Length, block[i].Length);
            }
        }
        if (problems.Count > 0)
        {
            Log.Error($"UI layout: pin container {context.NodeId} left children unplaced: {string.Join("; ", problems)}.", "ui");
        }
    }

    /// <inheritdoc/>
    protected override void ValidateChildParams(UiNode child, ILayoutParams parameters)
    {
        if (parameters is ParamsPin pins)
        {
            Validate(child, pins);
        }
    }

    private enum ResolveState
    {
        Unvisited,
        InProgress,
        Done,
        Failed,
    }

    private readonly record struct Span(float Start, float Length);

    // Resolves child `index` on `axis`, resolving the siblings it pins to first. A child whose pins dangle or form a cycle fails, and so does every child pinned to it.
    private static void Resolve(LayoutChildren children, int index, Axis axis, float extent, Span[] spans, Span[] inlineSpans, ResolveState[] state, List<int> chain, List<string> problems)
    {
        if (state[index] == ResolveState.Done || state[index] == ResolveState.Failed)
        {
            return;
        }
        LayoutChild child = children[index];
        chain.Add(index);
        if (state[index] == ResolveState.InProgress)
        {
            problems.Add($"pin cycle on the {axis} axis: {Chain(children, chain)}");
            foreach (int member in chain)
            {
                state[member] = ResolveState.Failed;
            }
            chain.RemoveAt(chain.Count - 1);
            return;
        }
        state[index] = ResolveState.InProgress;
        ParamsPin? parameters = child.ParamsOrNull<ParamsPin>();
        IReadOnlyList<Pin> pins = parameters == null ? Array.Empty<Pin>() : parameters.On(axis);
        float[] edges = new float[pins.Count];
        for (int p = 0; p < pins.Count; p++)
        {
            Pin pin = pins[p];
            float targetStart = 0;
            float targetLength = extent;
            if (pin.Target != null)
            {
                int target = IndexOf(children, pin.Target);
                if (target < 0)
                {
                    problems.Add($"child {child.Id} pins to node {pin.Target.Id}, which is no longer its sibling");
                    Fail(state, index, chain);
                    return;
                }
                Resolve(children, target, axis, extent, spans, inlineSpans, state, chain, problems);
                if (state[target] == ResolveState.Failed)
                {
                    Fail(state, index, chain);
                    return;
                }
                targetStart = spans[target].Start;
                targetLength = spans[target].Length;
            }
            edges[p] = targetStart + pin.Theirs * targetLength + pin.Offset;
        }
        SizeSpec spec = axis == Axis.Horizontal ? child.Width : child.Height;
        float length;
        if (pins.Count == 2)
        {
            length = Math.Max(0, (edges[1] - edges[0]) / (pins[1].Mine - pins[0].Mine));
        }
        else if (spec.Kind == SizeKind.Grow)
        {
            problems.Add($"child {child.Id} grows on the {axis} axis but has fewer than two pins there to size it");
            Fail(state, index, chain);
            return;
        }
        else if (axis == Axis.Horizontal)
        {
            length = child.WidthIn(float.PositiveInfinity);
        }
        else
        {
            length = child.MeasureHeight(inlineSpans[index].Length).Natural;
        }
        float start = pins.Count == 0 ? 0 : edges[0] - pins[0].Mine * length;
        spans[index] = new Span(start, length);
        state[index] = ResolveState.Done;
        chain.RemoveAt(chain.Count - 1);
    }

    private static void Fail(ResolveState[] state, int index, List<int> chain)
    {
        state[index] = ResolveState.Failed;
        chain.RemoveAt(chain.Count - 1);
    }

    private static int IndexOf(LayoutChildren children, UiNode target)
    {
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i].Is(target))
            {
                return i;
            }
        }
        return -1;
    }

    private static string Chain(LayoutChildren children, List<int> chain)
    {
        List<string> names = new List<string>();
        foreach (int index in chain)
        {
            names.Add(children[index].Id.ToString());
        }
        return string.Join(" -> ", names);
    }

    // Refuses pins that target anything but node's parent or a sibling, and pins that would close a cycle.
    private static void Validate(UiNode node, ParamsPin parameters)
    {
        UiNode parent = node.Parent!;
        foreach (Axis axis in new[] { Axis.Horizontal, Axis.Vertical })
        {
            foreach (Pin pin in parameters.On(axis))
            {
                if (pin.Target == null)
                {
                    continue;
                }
                if (pin.Target == node || pin.Target.Parent != parent)
                {
                    throw new InvalidOperationException($"UI layout: node {node.Id} pins to node {pin.Target.Id}, which isn't its sibling; pins target the parent (null) or a sibling.");
                }
                List<NodeId> chain = new List<NodeId> { node.Id };
                if (Reaches(pin.Target, node, axis, chain, new HashSet<UiNode>()))
                {
                    throw new InvalidOperationException($"UI layout: node {node.Id}'s {axis} pin would close a cycle: {string.Join(" -> ", chain)}.");
                }
            }
        }
    }

    // Whether following pins from `from` reaches `goal`. `seen` bounds the walk even if a cycle not through goal already exists (built from detached nodes, which are only checked once attached).
    private static bool Reaches(UiNode from, UiNode goal, Axis axis, List<NodeId> chain, HashSet<UiNode> seen)
    {
        chain.Add(from.Id);
        if (from == goal)
        {
            return true;
        }
        if (seen.Add(from) && from.LayoutParams is ParamsPin parameters)
        {
            foreach (Pin pin in parameters.On(axis))
            {
                if (pin.Target != null && Reaches(pin.Target, goal, axis, chain, seen))
                {
                    return true;
                }
            }
        }
        chain.RemoveAt(chain.Count - 1);
        return false;
    }
}
