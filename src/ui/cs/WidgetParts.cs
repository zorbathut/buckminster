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

    // A logical inline span [start, start + length) of a content box `width` wide, in physical x.
    public static float PhysicalX(float start, float length, float width, bool rtl)
    {
        return rtl ? width - start - length : start;
    }
}
