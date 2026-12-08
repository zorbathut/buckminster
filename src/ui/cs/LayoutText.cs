using System;
using System.Collections.Generic;
using Buckminster.Input;
using Buckminster.Text;

namespace Buckminster.Ui;

/// <summary>A leaf showing a paragraph of text: shaped, broken into lines at the width it is given, and aligned. Its minimum width is its widest word, and its natural width the unwrapped text, capped at <see cref="WrapWidth"/> ems so a long paragraph asks for a readable measure rather than one line. Its height follows from the width, and its baseline is its first line's. Characters are set in the first of <see cref="Families"/> that covers them, then the library's default font. Children are reported as an error and never placed.</summary>
public sealed class LayoutText : Layout
{
    // Laid-out glyphs at the last width painted, keyed by everything they depend on.
    private sealed record class GlyphCache(float Width, bool Rtl, TextGlyph[] Glyphs);

    private string text;
    private FontFamily[] families;
    private float size = 16;
    private float weight = 400;
    private float? wrapWidth = 35;
    private TextAlign align = TextAlign.Start;
    private Color color = Color.Black;
    private GlyphCache? glyphs;

    /// <summary>A paragraph of <paramref name="text"/> set in <paramref name="family"/>, whose library lays it out.</summary>
    public LayoutText(string text, FontFamily family)
    {
        this.text = text;
        families = [CheckFamily(family, nameof(family))];
    }

    /// <summary>The text shown.</summary>
    public string Text
    {
        get
        {
            return text;
        }
        set
        {
            if (text == value)
            {
                return;
            }
            Change(nameof(Text), Invalidation.Measure, () =>
            {
                text = value;
                glyphs = null;
            });
        }
    }

    /// <summary>The families the text is set in, in fallback order; all from one library. At least one.</summary>
    public IReadOnlyList<FontFamily> Families
    {
        get
        {
            return families;
        }
        set
        {
            if (value.Count == 0)
            {
                throw new ArgumentException("A text needs at least one font family.", nameof(Families));
            }
            FontFamily[] checkedFamilies = new FontFamily[value.Count];
            for (int index = 0; index < value.Count; index++)
            {
                checkedFamilies[index] = CheckFamily(value[index], nameof(Families));
                if (value[index].Library != value[0].Library)
                {
                    throw new ArgumentException($"Font family {index} belongs to another library than family 0; a text's families come from one library.", nameof(Families));
                }
            }
            if (checkedFamilies.AsSpan().SequenceEqual(families))
            {
                return;
            }
            Change(nameof(Families), Invalidation.Measure, () =>
            {
                families = checkedFamilies;
                glyphs = null;
            });
        }
    }

    /// <summary>The text's size in logical units (an em). Default 16.</summary>
    public float Size
    {
        get
        {
            return size;
        }
        set
        {
            if (!float.IsFinite(value) || value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(Size), value, "A text size must be finite and positive.");
            }
            if (size != value)
            {
                Change(nameof(Size), Invalidation.Measure, () =>
                {
                    size = value;
                    glyphs = null;
                });
            }
        }
    }

    /// <summary>The font weight, 1 to 1000 (400 regular, 700 bold), from a variable font's axis or the registered face nearest it. Default 400.</summary>
    public float Weight
    {
        get
        {
            return weight;
        }
        set
        {
            if (!float.IsFinite(value) || value < 1 || value > 1000)
            {
                throw new ArgumentOutOfRangeException(nameof(Weight), value, "A font weight must be between 1 and 1000.");
            }
            if (weight != value)
            {
                Change(nameof(Weight), Invalidation.Measure, () =>
                {
                    weight = value;
                    glyphs = null;
                });
            }
        }
    }

    /// <summary>The widest the text asks to be, in ems of <see cref="Size"/>: its natural width is its unwrapped width capped here (but never below its widest word). Null asks for the whole text on one line. Default 35.</summary>
    public float? WrapWidth
    {
        get
        {
            return wrapWidth;
        }
        set
        {
            if (value is float ems && (!float.IsFinite(ems) || ems <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(WrapWidth), value, "A wrap width must be finite and positive, or null.");
            }
            Set(ref wrapWidth, value, Invalidation.Measure, nameof(WrapWidth));
        }
    }

    /// <summary>Where lines sit across the text's width. Start and End follow the node's direction. Default Start.</summary>
    public TextAlign Align
    {
        get
        {
            return align;
        }
        set
        {
            if (align == value)
            {
                return;
            }
            Change(nameof(Align), Invalidation.Paint, () =>
            {
                align = value;
                glyphs = null;
            });
        }
    }

    /// <summary>The text's colour (straight alpha). Default black.</summary>
    public Color Color
    {
        get
        {
            return color;
        }
        set
        {
            Set(ref color, value, Invalidation.Paint, nameof(Color));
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
        (float min, float max) = Library.Measure(text, families, Style);
        float natural = wrapWidth is float ems ? Math.Max(min, Math.Min(max, ems * size)) : max;
        return new Extent(min, natural);
    }

    // Lines break at the width plus the fit slack, so a width that came back from measuring a hair short (padding added and taken off, or space shared out) doesn't wrap the last word.
    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        TextMetrics metrics = Library.Break(text, families, Style, width + Lengths.FitSlack);
        return new ExtentHeight(metrics.Height, metrics.Height, metrics.FirstBaseline);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        if (context.ChildCount > 0)
        {
            Log.ErrorOnce($"UI layout: node {context.NodeId} is text, which has no place for children; they stay unplaced.", "ui", this);
        }
        for (int index = 0; index < context.ChildCount; index++)
        {
            context.Child(index).Skip();
        }
    }

    /// <inheritdoc/>
    public override Semantics? Describe()
    {
        return new Semantics { Role = SemanticRole.Label, Value = text };
    }

    /// <inheritdoc/>
    public override void Paint(PaintContext context, Vector2F size)
    {
        bool rtl = context.Node.EffectiveDirection == Direction.Rtl;
        // A cache of a pure function of the text, its style, the width and direction, so filling it changes nothing observable.
        if (glyphs == null || glyphs.Width != size.X || glyphs.Rtl != rtl)
        {
            glyphs = new GlyphCache(size.X, rtl, Library.Glyphs(text, families, Style, size.X + Lengths.FitSlack, align, rtl));
        }
        // Lines broke and aligned within the width plus the fit slack, so lines aligned to the right edge (End, or Start in right-to-left text) or centred move back by it, or the half of it.
        bool rightAligned = align == (rtl ? TextAlign.Start : TextAlign.End);
        float shift = align == TextAlign.Center ? Lengths.FitSlack / 2 : rightAligned ? Lengths.FitSlack : 0;
        context.Glyphs(new Vector2F(-shift, 0), Library, this.size, glyphs.Glyphs, color);
    }

    private FontLibrary Library
    {
        get
        {
            return families[0].Library;
        }
    }

    private TextStyle Style
    {
        get
        {
            return new TextStyle(size, weight);
        }
    }

    private static FontFamily CheckFamily(FontFamily family, string name)
    {
        if (family.Library == null)
        {
            throw new ArgumentException("A font family must come from a FontLibrary (default(FontFamily) isn't one).", name);
        }
        return family;
    }
}
