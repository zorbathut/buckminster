using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

// What the widget layouts share in painting their parts.
internal static class WidgetParts
{
    // A part's box over `rect` (the layout's paint coordinates) in `state`; nothing where the look draws nothing.
    public static void Paint(PaintContext context, Rect2F rect, StyleBox box, BoxState state)
    {
        ResolvedBox resolved = box.Resolve(state);
        if (resolved.IsVisible && rect.Size.X > 0 && rect.Size.Y > 0)
        {
            context.Box(rect, resolved.Fill, resolved.CornerRadius, resolved.BorderWidth, resolved.Border);
        }
    }

    // The state of a part with its own hover and drag (a thumb): the node's disabled first, then dragged, then hovered.
    public static BoxState PartState(Node node, bool dragged, bool hovered)
    {
        if (!node.IsEnabled)
        {
            return BoxState.Disabled;
        }
        if (dragged)
        {
            return BoxState.Pressed;
        }
        return hovered ? BoxState.Hovered : BoxState.Normal;
    }

    // `rect` inset by `inset` on every side, never below nothing.
    public static Rect2F Inset(Rect2F rect, Thickness inset, bool rtl)
    {
        float left = rtl ? inset.End : inset.Start;
        float right = rtl ? inset.Start : inset.End;
        Vector2F min = new Vector2F(rect.Min.X + left, rect.Min.Y + inset.Top);
        Vector2F max = new Vector2F(Math.Max(min.X, rect.Max.X - right), Math.Max(min.Y, rect.Max.Y - inset.Bottom));
        return new Rect2F(min, max);
    }

    // A logical inline span [start, start + length) of a content box `width` wide, in physical x.
    public static float PhysicalX(float start, float length, float width, bool rtl)
    {
        return rtl ? width - start - length : start;
    }
}

// Where the pointers hovering a widget's node are, so a part (a thumb) knows whether one is over it. Hover itself is the node's, as input resolved it (Entered and Left), so a part never hovers when its node doesn't, as while another interaction owns the pointer; this only adds where.
internal sealed class PartHover
{
    private readonly Dictionary<Pointer, Vector2F?> pointers = new Dictionary<Pointer, Vector2F?>();

    public void Entered(Pointer pointer)
    {
        pointers.TryAdd(pointer, null);
    }

    public void Left(Pointer pointer)
    {
        pointers.Remove(pointer);
    }

    // A move over the node, at `at` in the layout's paint coordinates.
    public void Moved(Pointer pointer, Vector2F at)
    {
        if (pointers.ContainsKey(pointer))
        {
            pointers[pointer] = at;
        }
    }

    public bool Over(Rect2F rect)
    {
        foreach (Vector2F? at in pointers.Values)
        {
            if (at is Vector2F point && point.X >= rect.Min.X && point.X < rect.Max.X && point.Y >= rect.Min.Y && point.Y < rect.Max.Y)
            {
                return true;
            }
        }
        return false;
    }
}

// A check box's and a radio button's shared layout: an indicator at the inline start, then at most one content child, both centred across the row.
internal static class IndicatorRow
{
    public static Extent MeasureWidth(MeasureContext context, StyleIndicator style)
    {
        float lead = style.Size;
        if (context.ChildCount == 0)
        {
            return new Extent(lead, lead);
        }
        Check(context.ChildCount);
        lead += style.Gap;
        Extent content = context.Child(0).MeasureWidth();
        return new Extent(lead + content.Min, lead + content.Natural);
    }

    public static ExtentHeight MeasureHeight(MeasureContext context, float width, StyleIndicator style)
    {
        if (context.ChildCount == 0)
        {
            return new ExtentHeight(style.Size, style.Size, null);
        }
        Check(context.ChildCount);
        LayoutChild content = context.Child(0);
        ExtentHeight height = content.MeasureHeight(content.WidthIn(ContentWidth(width, style)));
        float natural = Math.Max(style.Size, height.Natural);
        float shift = (natural - height.Natural) / 2;
        return new ExtentHeight(Math.Max(style.Size, height.Min), natural, height.Baseline + shift);
    }

    public static void Arrange(ArrangeContext context, Vector2F size, StyleIndicator style)
    {
        if (context.ChildCount == 0)
        {
            return;
        }
        Check(context.ChildCount);
        LayoutChild content = context.Child(0);
        float width = content.WidthIn(ContentWidth(size.X, style));
        float height = Math.Min(size.Y, content.MeasureHeight(width).Natural);
        content.Place(style.Size + style.Gap, (size.Y - height) / 2, width, height);
    }

    // The indicator, and its mark while checked, in the node's state.
    public static void Paint(PaintContext context, Vector2F size, StyleIndicator style, bool on)
    {
        Node node = context.Node;
        bool rtl = node.EffectiveDirection == Direction.Rtl;
        BoxState state = node.State;
        float side = Math.Min(style.Size, size.Y);
        Rect2F indicator = Rect2F.FromMinSize(new Vector2F(WidgetParts.PhysicalX(0, style.Size, size.X, rtl), (size.Y - side) / 2), new Vector2F(Math.Min(style.Size, size.X), side));
        WidgetParts.Paint(context, indicator, on ? style.On ?? style.Off : style.Off, state);
        if (on)
        {
            WidgetParts.Paint(context, WidgetParts.Inset(indicator, style.Mark.Padding, rtl), style.Mark, state);
        }
    }

    private static float ContentWidth(float width, StyleIndicator style)
    {
        return Math.Max(0, width - style.Size - style.Gap);
    }

    private static void Check(int count)
    {
        if (count > 1)
        {
            throw new InvalidOperationException($"a check box or radio button holds one content node, not {count}.");
        }
    }
}
