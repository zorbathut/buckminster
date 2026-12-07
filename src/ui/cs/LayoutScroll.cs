using System;

namespace Buckminster.Ui;

/// <summary>A vertical scroll viewport over at most one child. The content is laid out at the viewport's width; if it is then taller than the viewport, <see cref="BarThickness"/> is reserved for a scrollbar and the content is laid out again at the narrower width. That decision is made once per arrange, so a bar can't flicker on and off. The content is placed at -<see cref="Offset"/>, clamped to the scrollable range, and clipped to the viewport when drawn.</summary>
public sealed class LayoutScroll : Layout
{
    private float barThickness;

    public LayoutScroll()
    {
        Offset = new UserValue<float>(0, () => null, value =>
        {
            if (!float.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "A scroll offset must be finite.");
            }
            return value;
        }, apply => Change(nameof(Offset), Invalidation.Arrange, apply));
    }

    /// <summary>The width reserved for a vertical scrollbar when the content overflows. Finite and non-negative.</summary>
    public float BarThickness
    {
        get
        {
            return barThickness;
        }
        set
        {
            Set(ref barThickness, Lengths.Check(value, nameof(BarThickness)), Invalidation.Measure, nameof(BarThickness));
        }
    }

    /// <summary>How far the content is scrolled, from its top, which the user changes by scrolling and the app may set too. Applied clamped to the scrollable range; the stored value is kept as set.</summary>
    public UserValue<float> Offset { get; }

    /// <summary>Whether the last arrange reserved the scrollbar.</summary>
    public bool BarShown { get; private set; }

    /// <summary>The content's height in the last arrange.</summary>
    public float ContentHeight { get; private set; }

    /// <inheritdoc/>
    public override bool ClipsChildren
    {
        get
        {
            return true;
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
        if (context.ChildCount == 0)
        {
            return default;
        }
        CheckSingle(context.ChildCount);
        // The minimum leaves room for the bar; the natural width assumes the content fits without one.
        Extent content = context.Child(0).MeasureWidth();
        return new Extent(content.Min + barThickness, Math.Max(content.Natural, content.Min + barThickness));
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        if (context.ChildCount == 0)
        {
            return default;
        }
        CheckSingle(context.ChildCount);
        LayoutChild content = context.Child(0);
        return new ExtentHeight(0, content.MeasureHeight(content.WidthIn(width)).Natural, null);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        if (context.ChildCount == 0)
        {
            BarShown = false;
            ContentHeight = 0;
            return;
        }
        CheckSingle(context.ChildCount);
        LayoutChild content = context.Child(0);
        float width = content.WidthIn(size.X);
        float height = content.MeasureHeight(width).Natural;
        bool bar = height > size.Y + Lengths.FitSlack;
        if (bar)
        {
            width = content.WidthIn(Math.Max(0, size.X - barThickness));
            height = content.MeasureHeight(width).Natural;
        }
        BarShown = bar;
        ContentHeight = height;
        float scrolled = Math.Clamp(Offset.Value, 0, Math.Max(0, height - size.Y));
        content.PlaceExact(0, -scrolled, width, Math.Max(height, size.Y));
    }

    private static void CheckSingle(int count)
    {
        if (count > 1)
        {
            throw new InvalidOperationException($"a scroll viewport holds one content node, not {count}.");
        }
    }
}
