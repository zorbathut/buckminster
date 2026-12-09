using System;
using System.Collections.Generic;
using Buckminster.Text;

namespace Buckminster.Ui;

// What text is set with once its overrides, its style and its node's inherited style are resolved: the one input measure and paint lay text out with, so a change to any of them shows as a different setting.
internal sealed record class TextSetting(FontLibrary Library, FontFamily[] Families, TextStyle Style, Color Color, bool OwnStyle)
{
    // Precedence, field by field: the layout's own override, then its own style, then the node's inherited text style (which ends at the theme's).
    public static TextSetting Resolve(Node node, StyleText? own, FontFamily[]? families, float? size, float? weight)
    {
        StyleText style = own ?? node.InheritedTextStyle;
        FontFamily[] chosen = families ?? [node.Root.FamilyOf(style)];
        return new TextSetting(chosen[0].Library, chosen, new TextStyle(size ?? style.Size, weight ?? style.Weight), style.Color, own != null);
    }

    // The text's colour: its own, then its own style's, then the ink it inherits (its button's, in the button's state), then the style it inherits.
    public Color Ink(Color? own, Node node)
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
