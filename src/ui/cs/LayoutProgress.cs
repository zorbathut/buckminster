using System;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>A progress bar: a track filled from the inline start as far as <see cref="Value"/> goes from <see cref="Min"/> to <see cref="Max"/>. Display only: nothing the user does changes it. Each is kept as set and the fill applies the value clamped, so they can be set in any order; while Max is no more than Min, it shows empty. It has no children, and paints from <see cref="Style"/> in its node's interaction state. Set a node up as one with <see cref="Widgets.Progress"/>.</summary>
public sealed class LayoutProgress : Layout
{
    private double value;
    private double min;
    private double max = 1;
    private StyleProgress? style;

    /// <summary>How far along it is. Finite; default 0.</summary>
    public double Value
    {
        get
        {
            return value;
        }
        set
        {
            Set(ref this.value, Finite(value, nameof(Value)), Invalidation.Paint, nameof(Value));
        }
    }

    /// <summary>The value at which it is empty. Finite; default 0.</summary>
    public double Min
    {
        get
        {
            return min;
        }
        set
        {
            Set(ref min, Finite(value, nameof(Min)), Invalidation.Paint, nameof(Min));
        }
    }

    /// <summary>The value at which it is full. Finite; default 1.</summary>
    public double Max
    {
        get
        {
            return max;
        }
        set
        {
            Set(ref max, Finite(value, nameof(Max)), Invalidation.Paint, nameof(Max));
        }
    }

    /// <summary>How full it shows, 0 to 1.</summary>
    public double Fraction
    {
        get
        {
            return max > min ? Math.Clamp((value - min) / (max - min), 0, 1) : 0;
        }
    }

    /// <summary>The parts' look, or null (the default) for the theme's (<see cref="Theme.Progress"/>).</summary>
    public StyleProgress? Style
    {
        get
        {
            return style;
        }
        set
        {
            if (Equals(style, value))
            {
                return;
            }
            value?.Validate("a progress bar's Style", Owner?.Root);
            Set(ref style, value, Invalidation.Measure, nameof(Style));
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
    public override bool MeasuresWithoutChildren
    {
        get
        {
            return true;
        }
    }

    /// <inheritdoc/>
    public override Extent MeasureWidth(MeasureContext context)
    {
        return new Extent(0, EffectiveStyle.Width);
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        float thickness = EffectiveStyle.Thickness;
        return new ExtentHeight(thickness, thickness, null);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        if (context.ChildCount > 0)
        {
            Log.ErrorOnce($"UI layout: node {context.NodeId} is a progress bar, which has no place for children; they stay unplaced.", "ui", this);
        }
        for (int index = 0; index < context.ChildCount; index++)
        {
            context.Child(index).Skip();
        }
    }

    /// <inheritdoc/>
    public override void Paint(PaintContext context, Vector2F size)
    {
        StyleProgress look = EffectiveStyle;
        BoxState state = context.Node.State;
        bool rtl = context.Node.EffectiveDirection == Direction.Rtl;
        WidgetParts.Paint(context, Rect2F.FromMinSize(Vector2F.Zero, size), look.Track, state);
        float filled = (float)(Fraction * size.X);
        WidgetParts.Paint(context, Rect2F.FromMinSize(new Vector2F(WidgetParts.PhysicalX(0, filled, size.X, rtl), 0), new Vector2F(filled, size.Y)), look.Fill, state);
    }

    /// <inheritdoc/>
    public override Semantics? Describe()
    {
        double top = Math.Max(min, max);
        return new Semantics { Role = SemanticRole.ProgressIndicator, Range = new SemanticRange(Math.Clamp(value, min, top), min, top, 0) };
    }

    private StyleProgress EffectiveStyle
    {
        get
        {
            Node node = Owner ?? throw new InvalidOperationException("UI progress bar: measured or painted with no node.");
            return style ?? node.Root.Theme.Progress;
        }
    }

    private static double Finite(double value, string name)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(name, value, $"A progress bar's {name} must be finite.");
        }
        return value;
    }
}
