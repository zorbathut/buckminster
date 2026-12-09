using System;
using System.Collections.Generic;
using Buckminster.Input;
using Buckminster.Text;

namespace Buckminster.Ui;

/// <summary>A leaf showing a paragraph of text: shaped, broken into lines at the width it is given, and aligned. Its minimum width is its widest word, and its natural width the unwrapped text, capped at <see cref="WrapWidth"/> ems so a long paragraph asks for a readable measure rather than one line. Its height follows from the width, and its baseline is its first line's. Characters are set in the first of <see cref="Families"/> that covers them, then the library's default font. Children are reported as an error and never placed.</summary>
public sealed class LayoutText : Layout
{
    // Laid-out glyphs at the last width painted, keyed by everything they depend on.
    private sealed record class GlyphCache(float Width, bool Rtl, TextSetting Setting, TextGlyph[] Glyphs);

    private string text;
    private StyleText? style;
    private FontFamily[]? families;
    private float? size;
    private float? weight;
    private float? wrapWidth = 35;
    private TextAlign align = TextAlign.Start;
    private Color? color;
    private GlyphCache? glyphs;

    /// <summary>A paragraph of <paramref name="text"/>, in the text style its node inherits unless it sets its own.</summary>
    public LayoutText(string text)
    {
        this.text = text;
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

    /// <summary>The text's own style, or null (the default) for the one its node inherits (<see cref="Node.InheritedTextStyle"/>). The properties below override single fields of whichever applies.</summary>
    public StyleText? Style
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
            value?.Validate("a text's Style", Owner?.Root);
            Change(nameof(Style), Invalidation.Measure, () =>
            {
                style = value;
                glyphs = null;
            });
        }
    }

    /// <summary>The families the text is set in, in fallback order and all from one library, over its style's family; null (the default) for the style's. At least one.</summary>
    public IReadOnlyList<FontFamily>? Families
    {
        get
        {
            return families;
        }
        set
        {
            FontFamily[]? checkedFamilies = value == null ? null : TextFamilies.Check(value, nameof(Families));
            if (checkedFamilies == null ? families == null : families != null && checkedFamilies.AsSpan().SequenceEqual(families))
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

    /// <summary>The text's size in logical units (an em), over its style's; null (the default) for the style's.</summary>
    public float? Size
    {
        get
        {
            return size;
        }
        set
        {
            if (value is float given && (!float.IsFinite(given) || given <= 0))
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

    /// <summary>The font weight, 1 to 1000 (400 regular, 700 bold), over its style's; null (the default) for the style's. Taken from a variable font's axis or the registered face nearest it.</summary>
    public float? Weight
    {
        get
        {
            return weight;
        }
        set
        {
            if (value is float given && (!float.IsFinite(given) || given < 1 || given > 1000))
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

    /// <summary>The widest the text asks to be, in ems of its size: its natural width is its unwrapped width capped here (but never below its widest word). Null asks for the whole text on one line. Default 35.</summary>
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

    /// <summary>The text's colour (straight alpha), over everything else; null (the default) for its own <see cref="Style"/>'s colour, else the ink its node inherits (<see cref="Node.InheritedInk"/>, such as its button's in the button's state), else its inherited style's colour.</summary>
    public Color? Color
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
        TextSetting setting = Setting;
        (float min, float max) = setting.Library.Measure(text, setting.Families, setting.Style);
        float natural = wrapWidth is float ems ? Math.Max(min, Math.Min(max, ems * setting.Style.Size)) : max;
        return new Extent(min, natural);
    }

    // Lines break at the width plus the fit slack, so a width that came back from measuring a hair short (padding added and taken off, or space shared out) doesn't wrap the last word.
    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        TextSetting setting = Setting;
        TextMetrics metrics = setting.Library.Break(text, setting.Families, setting.Style, width + Lengths.FitSlack);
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
        TextSetting setting = Setting;
        // A cache of a pure function of the text, its setting, the width and direction, so filling it changes nothing observable.
        if (glyphs == null || glyphs.Width != size.X || glyphs.Rtl != rtl || glyphs.Setting != setting)
        {
            glyphs = new GlyphCache(size.X, rtl, setting, setting.Library.Glyphs(text, setting.Families, setting.Style, size.X + Lengths.FitSlack, align, rtl));
        }
        // Lines broke and aligned within the width plus the fit slack, so lines aligned to the right edge (End, or Start in right-to-left text) or centred move back by it, or the half of it.
        bool rightAligned = align == (rtl ? TextAlign.Start : TextAlign.End);
        float shift = align == TextAlign.Center ? Lengths.FitSlack / 2 : rightAligned ? Lengths.FitSlack : 0;
        context.Glyphs(new Vector2F(-shift, 0), setting.Library, setting.Style.Size, glyphs.Glyphs, setting.Ink(color, context.Node));
    }

    // The text's setting, from its overrides over its style, its node's inherited one, or the theme's.
    private TextSetting Setting
    {
        get
        {
            Node node = Owner ?? throw new InvalidOperationException("UI text: measured or painted with no node.");
            return TextSetting.Resolve(node, style, families, size, weight);
        }
    }
}
