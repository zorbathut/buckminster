using System;
using System.Collections.Generic;
using Buckminster.Rhl;
using Buckminster.Text;

namespace Buckminster.Ui;

/// <summary>A node's decoration (<see cref="UiNode.Painter"/>): what it paints behind its content and children, such as a box or a background image. Painters are immutable values, compared by value, so one can be shared by many nodes and setting an equal one changes nothing.</summary>
public abstract record class Painter
{
    /// <summary>Paints into <paramref name="context"/> over the node's whole rectangle, (0, 0) to <paramref name="size"/>, in physical-direction coordinates (x rightward). Like measure, it must change nothing.</summary>
    public abstract void Paint(PaintContext context, Vector2F size);
}

/// <summary>A filled box over the whole node, with rounded corners and an inset border.</summary>
public sealed record class PainterBox : Painter
{
    /// <summary>A box of <paramref name="fill"/>, its corners rounded to <paramref name="cornerRadius"/>, with a border <paramref name="borderWidth"/> wide inside its edge in <paramref name="border"/>. Lengths are logical, finite and non-negative.</summary>
    public PainterBox(Color fill, float cornerRadius, float borderWidth, Color border)
    {
        Fill = fill;
        CornerRadius = Lengths.Check(cornerRadius, nameof(cornerRadius));
        BorderWidth = Lengths.Check(borderWidth, nameof(borderWidth));
        Border = border;
    }

    /// <summary>The colour inside the border.</summary>
    public Color Fill { get; }

    /// <summary>The corners' radius, capped by half the box's smaller side when drawn.</summary>
    public float CornerRadius { get; }

    /// <summary>The border's width, inside the box's edge.</summary>
    public float BorderWidth { get; }

    /// <summary>The border's colour.</summary>
    public Color Border { get; }

    /// <inheritdoc/>
    public override void Paint(PaintContext context, Vector2F size)
    {
        context.Box(new Rect2F(Vector2F.Zero, size), Fill, CornerRadius, BorderWidth, Border);
    }
}

/// <summary>An image stretched over the whole node.</summary>
public sealed record class PainterImage : Painter
{
    /// <summary>The <paramref name="uv"/> region of <paramref name="texture"/> (0 to 1 across the texture), multiplied by <paramref name="tint"/>. The texture must hold premultiplied colour (<see cref="TextureContents.ColorPremultiplied"/>).</summary>
    public PainterImage(Texture texture, Rect2F uv, Color tint)
    {
        Texture = PaintContext.CheckImageTexture(texture, nameof(texture));
        Uv = PaintContext.CheckUv(uv, nameof(uv));
        Tint = tint;
    }

    /// <summary>The texture drawn.</summary>
    public Texture Texture { get; }

    /// <summary>The region of the texture drawn, 0 to 1 across it; inverted on an axis (Max below Min), it mirrors the image along that axis.</summary>
    public Rect2F Uv { get; }

    /// <summary>Multiplies the texels.</summary>
    public Color Tint { get; }

    /// <inheritdoc/>
    public override void Paint(PaintContext context, Vector2F size)
    {
        context.Image(new Rect2F(Vector2F.Zero, size), Texture, Uv, Tint);
    }
}

/// <summary>Where a painter or a layout's <see cref="Layout.Paint"/> puts what it draws. It is valid only during that call, and coordinates are logical, relative to the box being painted.</summary>
public sealed class PaintContext
{
    private readonly List<DrawCommand> commands;
    private readonly Vector2F origin;
    private bool closed;

    internal PaintContext(UiNode node, List<DrawCommand> commands, Vector2F origin)
    {
        Node = node;
        this.commands = commands;
        this.origin = origin;
    }

    /// <summary>The node being painted.</summary>
    public UiNode Node { get; }

    /// <summary>A box over <paramref name="rect"/> of <paramref name="fill"/>, its corners rounded to <paramref name="cornerRadius"/>, with a border <paramref name="borderWidth"/> wide inside its edge in <paramref name="border"/>.</summary>
    public void Box(Rect2F rect, Color fill, float cornerRadius, float borderWidth, Color border)
    {
        CheckOpen();
        CheckRect(rect);
        Lengths.Check(cornerRadius, nameof(cornerRadius));
        Lengths.Check(borderWidth, nameof(borderWidth));
        commands.Add(new DrawCommand(DrawCommandKind.Box, Offset(rect), fill, border, cornerRadius, borderWidth, null, default, null));
    }

    /// <summary>The <paramref name="uv"/> region of <paramref name="texture"/> (0 to 1 across it) stretched over <paramref name="rect"/>, multiplied by <paramref name="tint"/>. The texture must hold premultiplied colour (<see cref="TextureContents.ColorPremultiplied"/>).</summary>
    public void Image(Rect2F rect, Texture texture, Rect2F uv, Color tint)
    {
        CheckOpen();
        CheckRect(rect);
        CheckUv(uv, nameof(uv));
        CheckImageTexture(texture, nameof(texture));
        commands.Add(new DrawCommand(DrawCommandKind.Image, Offset(rect), tint, default, 0, 0, texture, uv, null));
    }

    /// <summary>Glyphs laid out by <paramref name="fonts"/> at <paramref name="size"/> logical units (by <c>FontLibrary.Glyphs</c>), each positioned from <paramref name="origin"/>, in <paramref name="color"/>. They are rasterized when drawn, at the UI's scale, so they stay crisp at any scale.</summary>
    public void Glyphs(Vector2F origin, FontLibrary fonts, float size, TextGlyph[] glyphs, Color color)
    {
        CheckOpen();
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y))
        {
            throw new ArgumentOutOfRangeException(nameof(origin), origin, "A glyph origin must be finite.");
        }
        if (!float.IsFinite(size) || size <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "A text size must be finite and positive.");
        }
        Vector2F at = origin + this.origin;
        // Copied, since the command is retained and the caller's array isn't ours.
        commands.Add(new DrawCommand(DrawCommandKind.Glyphs, new Rect2F(at, at), color, default, 0, 0, null, default, new GlyphRun(fonts, size, (TextGlyph[])glyphs.Clone())));
    }

    internal void Close()
    {
        closed = true;
    }

    // The UI blends premultiplied colour, so an image must be premultiplied colour; anything else would draw wrong without a word.
    internal static Texture CheckImageTexture(Texture texture, string name)
    {
        if (texture.Contents != TextureContents.ColorPremultiplied)
        {
            throw new ArgumentException($"UI images draw premultiplied colour, but this texture was created as {texture.Contents}; premultiply straight sRGB texels with Texels.PremultiplyRgba8Srgb and create it as ColorPremultiplied.", name);
        }
        return texture;
    }

    // A UV rect may be inverted on an axis (Max below Min), which mirrors the image along it.
    internal static Rect2F CheckUv(Rect2F uv, string name)
    {
        if (!float.IsFinite(uv.Min.X) || !float.IsFinite(uv.Min.Y) || !float.IsFinite(uv.Max.X) || !float.IsFinite(uv.Max.Y))
        {
            throw new ArgumentOutOfRangeException(name, uv, "A UV rectangle must be finite.");
        }
        return uv;
    }

    private Rect2F Offset(Rect2F rect)
    {
        return new Rect2F(rect.Min + origin, rect.Max + origin);
    }

    private void CheckOpen()
    {
        if (closed)
        {
            throw new InvalidOperationException($"UI paint: node {Node.Id}'s paint context was used after its paint call returned.");
        }
    }

    private static void CheckRect(Rect2F rect)
    {
        if (!float.IsFinite(rect.Min.X) || !float.IsFinite(rect.Min.Y) || !float.IsFinite(rect.Max.X) || !float.IsFinite(rect.Max.Y) || rect.Max.X < rect.Min.X || rect.Max.Y < rect.Min.Y)
        {
            throw new ArgumentOutOfRangeException(nameof(rect), rect, "A paint rectangle must be finite, with Max at or beyond Min on each axis.");
        }
    }
}

internal enum DrawCommandKind
{
    Box,
    Image,
    Glyphs,
}

// One retained draw command, in its node's local logical coordinates. Image commands carry their texture and UV region; Glyphs commands their run, positioned from Rect.Min (an empty rect); a Box's colour is Fill, an Image's tint is Fill, and so is a run's colour.
internal readonly record struct DrawCommand(DrawCommandKind Kind, Rect2F Rect, Color Fill, Color Border, float CornerRadius, float BorderWidth, Texture? Texture, Rect2F Uv, GlyphRun? Glyphs);

// Glyphs as a font library laid them out: no atlas positions, which are the renderer's and change when its atlas resets.
internal sealed record class GlyphRun(FontLibrary Fonts, float Size, TextGlyph[] Glyphs);
