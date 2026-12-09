using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

/// <summary>Lays children out left to right (start to end), wrapping to a new line when the next one doesn't fit. Each child takes its natural width capped by the line's width; a line is as tall as its tallest child.</summary>
public sealed class LayoutFlow : Layout
{
    private float gap;
    private float lineGap;

    /// <summary>The space between children on a line. Finite and non-negative.</summary>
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

    /// <summary>The space between lines. Finite and non-negative.</summary>
    public float LineGap
    {
        get
        {
            return lineGap;
        }
        set
        {
            Set(ref lineGap, Lengths.Check(value, nameof(LineGap)), Invalidation.Measure, nameof(LineGap));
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
            min = Math.Max(min, child.Min);
            natural += child.Natural;
        }
        if (children.Count > 1)
        {
            natural += gap * (children.Count - 1);
        }
        return new Extent(min, natural);
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        List<Line> lines = Lines(context.Children(NodeSlot.Items), width);
        float min = 0;
        float natural = 0;
        foreach (Line line in lines)
        {
            min += line.MinHeight;
            natural += line.Height;
        }
        float gaps = lines.Count > 1 ? lineGap * (lines.Count - 1) : 0;
        return new ExtentHeight(min + gaps, natural + gaps, null);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        LayoutChildren children = context.Children(NodeSlot.Items);
        List<Line> lines = Lines(children, size.X);
        float block = 0;
        foreach (Line line in lines)
        {
            float inline = 0;
            for (int i = line.First; i < line.First + line.Count; i++)
            {
                LayoutChild child = children[i];
                float width = child.WidthIn(size.X);
                child.Place(inline, block, width, line.Height);
                inline += width + gap;
            }
            block += line.Height + lineGap;
        }
    }

    private readonly record struct Line(int First, int Count, float MinHeight, float Height);

    private List<Line> Lines(LayoutChildren children, float width)
    {
        List<Line> lines = new List<Line>();
        int first = 0;
        float used = 0;
        float minHeight = 0;
        float height = 0;
        int count = children.Count;
        for (int i = 0; i < count; i++)
        {
            LayoutChild item = children[i];
            float itemWidth = item.WidthIn(width);
            if (i > first && used + gap + itemWidth > width + Lengths.FitSlack)
            {
                lines.Add(new Line(first, i - first, minHeight, height));
                first = i;
                used = 0;
                minHeight = 0;
                height = 0;
            }
            ExtentHeight extent = item.MeasureHeight(itemWidth);
            used += (i > first ? gap : 0) + itemWidth;
            minHeight = Math.Max(minHeight, extent.Min);
            height = Math.Max(height, extent.Natural);
        }
        if (count > first)
        {
            lines.Add(new Line(first, count - first, minHeight, height));
        }
        return lines;
    }
}
