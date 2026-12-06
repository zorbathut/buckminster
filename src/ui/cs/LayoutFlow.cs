using System;
using System.Collections.Generic;
using System.Numerics;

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
            Set(ref gap, Lengths.Check(value, nameof(Gap)), LayoutInvalidation.Measure, nameof(Gap));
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
            Set(ref lineGap, Lengths.Check(value, nameof(LineGap)), LayoutInvalidation.Measure, nameof(LineGap));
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
            min = Math.Max(min, child.Min);
            natural += child.Natural;
        }
        if (context.ChildCount > 1)
        {
            natural += gap * (context.ChildCount - 1);
        }
        return new Extent(min, natural);
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        List<Line> lines = Lines(context.ChildCount, context.Child, width);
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
    public override void Arrange(ArrangeContext context, Vector2 size)
    {
        List<Line> lines = Lines(context.ChildCount, context.Child, size.X);
        float block = 0;
        foreach (Line line in lines)
        {
            float inline = 0;
            for (int i = line.First; i < line.First + line.Count; i++)
            {
                LayoutChild child = context.Child(i);
                float width = child.WidthIn(size.X);
                child.Place(inline, block, width, line.Height);
                inline += width + gap;
            }
            block += line.Height + lineGap;
        }
    }

    private readonly record struct Line(int First, int Count, float MinHeight, float Height);

    private List<Line> Lines(int count, Func<int, LayoutChild> child, float width)
    {
        List<Line> lines = new List<Line>();
        int first = 0;
        float used = 0;
        float minHeight = 0;
        float height = 0;
        for (int i = 0; i < count; i++)
        {
            LayoutChild item = child(i);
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
