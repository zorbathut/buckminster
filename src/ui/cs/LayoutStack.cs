using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

/// <summary>Lays children out in a row (<see cref="Axis.Horizontal"/>) or a column (<see cref="Axis.Vertical"/>), <see cref="Gap"/> apart. Space along the axis is shared by <see cref="Distribution.Distribute"/>; across it, each child gets the full content size and sits by its own alignment, or fills it if it grows.</summary>
public sealed class LayoutStack : Layout
{
    private Axis axis;
    private float gap;

    /// <summary>A stack along <paramref name="axis"/>.</summary>
    public LayoutStack(Axis axis)
    {
        this.axis = axis;
    }

    /// <summary>The direction children follow each other.</summary>
    public Axis Axis
    {
        get
        {
            return axis;
        }
        set
        {
            Set(ref axis, value, Invalidation.Measure, nameof(Axis));
        }
    }

    /// <summary>The space between adjacent children. Finite and non-negative.</summary>
    public float Gap
    {
        get
        {
            return gap;
        }
        set
        {
            Set(ref gap, Lengths.Check(value, nameof(Gap)), Invalidation.Measure, nameof(Gap));
        }
    }

    /// <inheritdoc/>
    public override Type? ParamsType
    {
        get
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public override IReadOnlyList<NodeSlot> Slots
    {
        get
        {
            return [NodeSlot.Items];
        }
    }

    /// <inheritdoc/>
    public override Extent MeasureWidth(MeasureContext context)
    {
        LayoutChildren children = context.Children(NodeSlot.Items);
        float min = 0;
        float natural = 0;
        for (int i = 0; i < children.Count; i++)
        {
            Extent child = children[i].MeasureWidth();
            if (axis == Axis.Horizontal)
            {
                min += child.Min;
                natural += child.Natural;
            }
            else
            {
                min = Math.Max(min, child.Min);
                natural = Math.Max(natural, child.Natural);
            }
        }
        if (axis == Axis.Horizontal)
        {
            float gaps = Gaps(children.Count);
            min += gaps;
            natural += gaps;
        }
        return new Extent(min, natural);
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        LayoutChildren children = context.Children(NodeSlot.Items);
        int count = children.Count;
        float min = 0;
        float natural = 0;
        if (axis == Axis.Horizontal)
        {
            float[] widths = RowWidths(children, width);
            for (int i = 0; i < count; i++)
            {
                LayoutChild child = children[i];
                ExtentHeight extent = child.MeasureHeight(child.WidthIn(widths[i]));
                min = Math.Max(min, extent.Min);
                natural = Math.Max(natural, extent.Natural);
            }
            return new ExtentHeight(min, natural, null);
        }
        for (int i = 0; i < count; i++)
        {
            LayoutChild child = children[i];
            ExtentHeight extent = child.MeasureHeight(child.WidthIn(width));
            min += extent.Min;
            natural += extent.Natural;
        }
        float gaps = Gaps(count);
        return new ExtentHeight(min + gaps, natural + gaps, null);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        LayoutChildren children = context.Children(NodeSlot.Items);
        int count = children.Count;
        float[] sizes = new float[count];
        if (axis == Axis.Horizontal)
        {
            DistributionItem[] items = new DistributionItem[count];
            for (int i = 0; i < count; i++)
            {
                items[i] = children[i].WidthItem();
            }
            Distribution.Distribute(items, size.X - Gaps(count), sizes);
            float inline = 0;
            for (int i = 0; i < count; i++)
            {
                children[i].Place(inline, 0, sizes[i], size.Y);
                inline += sizes[i] + gap;
            }
            return;
        }
        DistributionItem[] heights = new DistributionItem[count];
        for (int i = 0; i < count; i++)
        {
            LayoutChild child = children[i];
            heights[i] = child.HeightItem(child.WidthIn(size.X));
        }
        Distribution.Distribute(heights, size.Y - Gaps(count), sizes);
        float block = 0;
        for (int i = 0; i < count; i++)
        {
            children[i].Place(0, block, size.X, sizes[i]);
            block += sizes[i] + gap;
        }
    }

    private float[] RowWidths(LayoutChildren children, float width)
    {
        int count = children.Count;
        DistributionItem[] items = new DistributionItem[count];
        for (int i = 0; i < count; i++)
        {
            items[i] = children[i].WidthItem();
        }
        float[] widths = new float[count];
        Distribution.Distribute(items, width - Gaps(count), widths);
        return widths;
    }

    private float Gaps(int count)
    {
        return count > 1 ? gap * (count - 1) : 0;
    }
}
