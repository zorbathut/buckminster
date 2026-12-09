using System;
using Buckminster.Rhl;

namespace Buckminster.Ui;

/// <summary>A leaf showing an image as its content. Its natural width is the texture's width in texels, taken as logical units, and it can shrink to nothing; its height follows its width at the texture's aspect ratio. Children are reported as an error and never placed.</summary>
public sealed class LayoutImage : Layout
{
    private Texture texture;
    private Rect2F uv = new Rect2F(Vector2F.Zero, Vector2F.One);
    private Color tint = Color.White;

    /// <summary>An image of all of <paramref name="texture"/>, untinted. The texture must hold premultiplied colour (<see cref="TextureContents.ColorPremultiplied"/>).</summary>
    public LayoutImage(Texture texture)
    {
        this.texture = PaintContext.CheckImageTexture(texture, nameof(texture));
    }

    /// <summary>The texture shown, which must hold premultiplied colour.</summary>
    public Texture Texture
    {
        get
        {
            return texture;
        }
        set
        {
            Set(ref texture, PaintContext.CheckImageTexture(value, nameof(Texture)), Invalidation.Measure, nameof(Texture));
        }
    }

    /// <summary>The region of the texture shown, 0 to 1 across it; inverted on an axis (Max below Min), it mirrors the image along that axis. Default all of it.</summary>
    public Rect2F Uv
    {
        get
        {
            return uv;
        }
        set
        {
            Set(ref uv, PaintContext.CheckUv(value, nameof(Uv)), Invalidation.Paint, nameof(Uv));
        }
    }

    /// <summary>Multiplies the texels. Default white.</summary>
    public Color Tint
    {
        get
        {
            return tint;
        }
        set
        {
            Set(ref tint, value, Invalidation.Paint, nameof(Tint));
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
        return new Extent(0, texture.Width);
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        float height = width * texture.Height / texture.Width;
        return new ExtentHeight(height, height, null);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        if (context.ChildCount > 0)
        {
            Log.ErrorOnce($"UI layout: node {context.NodeId} is an image, which has no place for children; they stay unplaced.", "ui", this);
        }
        for (int index = 0; index < context.ChildCount; index++)
        {
            context.Child(index).Skip();
        }
    }

    /// <inheritdoc/>
    public override void Paint(PaintContext context, Vector2F size)
    {
        context.Image(new Rect2F(Vector2F.Zero, size), texture, uv, tint);
    }
}
