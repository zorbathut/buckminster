using System;
using System.Collections.Generic;
using Buckminster.Text;

namespace Buckminster.Ui;

// What text is set with once its overrides, its style and its node's inherited style are resolved: the one input measure and paint lay text out with, so a change to any of them shows as a different setting.
internal sealed record class TextSetting(FontLibrary Library, FontFamily[] Families, TextStyle Style, Color Color, bool OwnStyle)
{
    // Precedence, field by field: the layout's own override, then its own style, then the node's inherited text style (which ends at the theme's).
    public static TextSetting Resolve(UiNode node, StyleText? own, FontFamily[]? families, float? size, float? weight)
    {
        StyleText style = own ?? node.InheritedTextStyle;
        FontFamily[] chosen = families ?? [node.Root!.FamilyOf(style)];
        return new TextSetting(chosen[0].Library, chosen, new TextStyle(size ?? style.Size, weight ?? style.Weight), style.Color, own != null);
    }

    // The text's colour: its own, then its own style's, then the ink it inherits (its button's, in the button's state), then the style it inherits.
    public Color Ink(Color? own, UiNode node)
    {
        if (own is Color given)
        {
            return given;
        }
        if (OwnStyle)
        {
            return Color;
        }
        return node.InheritedInk ?? Color;
    }

    public bool Equals(TextSetting? other)
    {
        return other != null && Library == other.Library && Families.AsSpan().SequenceEqual(other.Families) && Style.Equals(other.Style) && Color.Equals(other.Color) && OwnStyle == other.OwnStyle;
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Library, Families.Length, Style, Color);
    }
}

// Laid-out glyphs at the last width painted, keyed by everything they depend on, and painted the way text measured with the fit slack must be.
internal sealed class TextGlyphCache
{
    private sealed record class Entry(string Text, float Width, bool Rtl, TextAlign Align, TextSetting Setting, TextGlyph[] Glyphs);

    private Entry? entry;

    public void Clear()
    {
        entry = null;
    }

    // Paints `text` broken and aligned within `width`, from `origin` in the layout's paint coordinates.
    public void Paint(PaintContext context, Vector2F origin, string text, TextSetting setting, float width, TextAlign align, Color ink)
    {
        bool rtl = context.Node.EffectiveDirection == Direction.Rtl;
        // A cache of a pure function of the text, its setting, the width, alignment and direction, so filling it changes nothing observable.
        if (entry == null || entry.Text != text || entry.Width != width || entry.Rtl != rtl || entry.Align != align || entry.Setting != setting)
        {
            entry = new Entry(text, width, rtl, align, setting, setting.Library.Glyphs(text, setting.Families, setting.Style, width + Lengths.FitSlack, align, rtl));
        }
        // Lines broke and aligned within the width plus the fit slack, so lines aligned to the right edge (End, or Start in right-to-left text) or centred move back by it, or the half of it.
        bool rightAligned = align == (rtl ? TextAlign.Start : TextAlign.End);
        float shift = align == TextAlign.Center ? Lengths.FitSlack / 2 : rightAligned ? Lengths.FitSlack : 0;
        context.Glyphs(new Vector2F(origin.X - shift, origin.Y), setting.Library, setting.Style.Size, entry.Glyphs, ink);
    }
}

internal static class TextFamilies
{
    // A text's own families: at least one, each a real family, all from one library.
    public static FontFamily[] Check(IReadOnlyList<FontFamily> value, string name)
    {
        if (value.Count == 0)
        {
            throw new ArgumentException("A text needs at least one font family.", name);
        }
        FontFamily[] checkedFamilies = new FontFamily[value.Count];
        for (int index = 0; index < value.Count; index++)
        {
            if (value[index].Library == null)
            {
                throw new ArgumentException("A font family must come from a FontLibrary (default(FontFamily) isn't one).", name);
            }
            if (value[index].Library != value[0].Library)
            {
                throw new ArgumentException($"Font family {index} belongs to another library than family 0; a text's families come from one library.", name);
            }
            checkedFamilies[index] = value[index];
        }
        return checkedFamilies;
    }
}
