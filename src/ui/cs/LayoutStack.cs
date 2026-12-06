using System;
using System.Numerics;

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
            Set(ref axis, value, LayoutInvalidation.Measure, nameof(Axis));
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
            Set(ref gap, Lengths.Check(value, nameof(Gap)), LayoutInvalidation.Measure, nameof(Gap));
        }
    }

    /// <inheritdoc/>
    public override Type? SlotType
    {
        get
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public override Extent MeasureWidth(MeasureContext context)
    {
        float min = 0;
        float natural = 0;
        for (int i = 0; i < context.ChildCount; i++)
        {
            Extent child = context.Child(i).MeasureWidth();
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
            float gaps = Gaps(context.ChildCount);
            min += gaps;
            natural += gaps;
        }
        return new Extent(min, natural);
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        int count = context.ChildCount;
        float min = 0;
        float natural = 0;
        if (axis == Axis.Horizontal)
        {
            float[] widths = RowWidths(context, width);
            for (int i = 0; i < count; i++)
            {
                LayoutChild child = context.Child(i);
                ExtentHeight extent = child.MeasureHeight(child.WidthIn(widths[i]));
                min = Math.Max(min, extent.Min);
                natural = Math.Max(natural, extent.Natural);
            }
            return new ExtentHeight(min, natural, null);
        }
        for (int i = 0; i < count; i++)
        {
            LayoutChild child = context.Child(i);
            ExtentHeight extent = child.MeasureHeight(child.WidthIn(width));
            min += extent.Min;
            natural += extent.Natural;
        }
        float gaps = Gaps(count);
        return new ExtentHeight(min + gaps, natural + gaps, null);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2 size)
    {
        int count = context.ChildCount;
        float[] sizes = new float[count];
        if (axis == Axis.Horizontal)
        {
            DistributionItem[] items = new DistributionItem[count];
            for (int i = 0; i < count; i++)
            {
                items[i] = context.Child(i).WidthItem();
            }
            Distribution.Distribute(items, size.X - Gaps(count), sizes);
            float inline = 0;
            for (int i = 0; i < count; i++)
            {
                context.Child(i).Place(inline, 0, sizes[i], size.Y);
                inline += sizes[i] + gap;
            }
            return;
        }
        DistributionItem[] heights = new DistributionItem[count];
        for (int i = 0; i < count; i++)
        {
            LayoutChild child = context.Child(i);
            heights[i] = child.HeightItem(child.WidthIn(size.X));
        }
        Distribution.Distribute(heights, size.Y - Gaps(count), sizes);
        float block = 0;
        for (int i = 0; i < count; i++)
        {
            context.Child(i).Place(0, block, size.X, sizes[i]);
            block += sizes[i] + gap;
        }
    }

    private float[] RowWidths(MeasureContext context, float width)
    {
        int count = context.ChildCount;
        DistributionItem[] items = new DistributionItem[count];
        for (int i = 0; i < count; i++)
        {
            items[i] = context.Child(i).WidthItem();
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
