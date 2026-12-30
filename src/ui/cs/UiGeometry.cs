using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Buckminster.Rhl;
using Buckminster.Rll;
using Buckminster.Text;

namespace Buckminster.Ui;

// One vertex of the UI shader set (src/ui/hlsl/ui.hlsl), in physical pixels of the target, y down; colours are premultiplied. Every vertex of a quad carries the whole command (its rect's half size and the pixel's offset from the rect's centre, its colours and shape), so the fragment shader computes a rounded box's coverage and border from a signed distance, and its clip from the pixel's position.
[StructLayout(LayoutKind.Sequential)]
internal struct VertexUi
{
    public Vector2F Position;
    public Vector2F Local;
    public Vector2F HalfSize;
    public Vector2F Uv;
    public Color Fill;
    public Color Border;
    // The shader reads it as one float4 (min.x, min.y, max.x, max.y), Rect2F's field order; a test pins the layout.
    public Rect2F Clip;
    // Corner radius, border width, mode (0 a box or image, 1 a glyph: its texture's red channel is coverage), unused.
    public Vector4F Shape;

    public static VertexLayout CreateLayout()
    {
        return new VertexLayout(96,
        [
            new VertexElement("POSITION", 0, RenderVertexFormat.Float32x2, 0),
            new VertexElement("TEXCOORD", 0, RenderVertexFormat.Float32x2, 8),
            new VertexElement("TEXCOORD", 1, RenderVertexFormat.Float32x2, 16),
            new VertexElement("TEXCOORD", 2, RenderVertexFormat.Float32x2, 24),
            new VertexElement("COLOR", 0, RenderVertexFormat.Float32x4, 32),
            new VertexElement("COLOR", 1, RenderVertexFormat.Float32x4, 48),
            new VertexElement("TEXCOORD", 3, RenderVertexFormat.Float32x4, 64),
            new VertexElement("TEXCOORD", 4, RenderVertexFormat.Float32x4, 80),
        ]);
    }
}

// A run of consecutive draw commands that share a texture, drawn as one mesh: an image's texture, a glyph atlas page (whose texture the renderer makes), or neither, drawn with a white one.
internal sealed class UiBatch
{
    public UiBatch(Texture? texture, AtlasPage? page)
    {
        Texture = texture;
        Page = page;
    }

    public Texture? Texture { get; }
    public AtlasPage? Page { get; }
    public List<VertexUi> Vertices { get; } = new List<VertexUi>();
    public List<uint> Indices { get; } = new List<uint>();
}

// Gathers a painted root's draw lists into batches, in paint order: layers bottom first, each layer's root and then its popups in open order, each subtree parent before children. Commands are mapped from their node's logical rect onto its snapped physical rect, clipped by every clipping ancestor, and culled when wholly clipped. Pure: it needs no device.
internal static class UiGeometry
{
    // Quads extend at least a pixel past their rect on every side, so the shader's anti-aliased edge isn't cut off.
    private const float AntiAliasMargin = 1;

    // Glyphs are rasterized into atlas (a cache fill) as they are first drawn.
    public static List<UiBatch> Build(UiRoot root, Vector2F targetPixels, GlyphAtlas atlas)
    {
        List<UiBatch> batches = new List<UiBatch>();
        // A root draws only inside its own rect, whatever the target holds beyond it.
        Rect2F rootRect = root.PixelRect;
        Rect2F target = new Rect2F(Vector2F.Max(Vector2F.Zero, rootRect.Min), Vector2F.Min(targetPixels, rootRect.Max));
        atlas.BeginFrame();
        foreach (UiNode top in root.TopsInOrder())
        {
            Walk(top, target, top.EffectiveScale, atlas, batches);
        }
        return batches;
    }

    // `scale` is the node's effective scale, carried down rather than walked up for every node.
    private static void Walk(UiNode node, Rect2F clip, float scale, GlyphAtlas atlas, List<UiBatch> batches)
    {
        if (!node.IsPlacedSelf)
        {
            return;
        }
        Vector2F size = node.Size;
        Rect2F edges = node.PhysicalEdges();
        Vector2F origin = edges.Min;
        Vector2F extent = edges.Size;
        Vector2F perUnit = new Vector2F(size.X > 0 ? extent.X / size.X : scale, size.Y > 0 ? extent.Y / size.Y : scale);
        Rect2F ownClip = node.Layout != null && node.Layout.ClipsContent ? new Rect2F(Vector2F.Max(clip.Min, edges.Min), Vector2F.Min(clip.Max, edges.Max)) : clip;
        EmitList(node, node.DrawList, origin, perUnit, scale, ownClip, atlas, batches);
        Rect2F childClip = clip;
        if (node.ClipsDescendants)
        {
            childClip = new Rect2F(Vector2F.Max(clip.Min, edges.Min), Vector2F.Min(clip.Max, edges.Max));
        }
        if (childClip.Min.X < childClip.Max.X && childClip.Min.Y < childClip.Max.Y)
        {
            foreach (UiNode child in node.ChildrenInPaintOrder)
            {
                Walk(child, childClip, scale * child.Zoom, atlas, batches);
            }
        }
        // Inside the node's edge, so only its ancestors' clips apply.
        EmitList(node, node.OverlayList, origin, perUnit, scale, clip, atlas, batches);
    }

    private static void EmitList(UiNode node, IReadOnlyList<DrawCommand> commands, Vector2F origin, Vector2F perUnit, float scale, Rect2F clip, GlyphAtlas atlas, List<UiBatch> batches)
    {
        foreach (DrawCommand command in commands)
        {
            if (command.Texture != null && command.Texture.IsDisposed)
            {
                Log.ErrorOnce($"UI: node {node.Id} draws a texture that was disposed; that image is skipped until the node stops drawing it.", "ui", node);
                continue;
            }
            if (command.Glyphs != null)
            {
                if (command.Glyphs.Fonts.IsDisposed)
                {
                    Log.ErrorOnce($"UI: node {node.Id} draws text from a font library that was disposed; that text is skipped until the node stops drawing it.", "ui", node);
                    continue;
                }
                EmitGlyphs(command, command.Glyphs, origin, perUnit, scale, clip, atlas, batches);
                continue;
            }
            Emit(command, origin, perUnit, scale, clip, batches);
        }
    }

    private static void Emit(DrawCommand command, Vector2F origin, Vector2F perUnit, float scale, Rect2F clip, List<UiBatch> batches)
    {
        Vector2F min = origin + command.Rect.Min * perUnit;
        Vector2F max = origin + command.Rect.Max * perUnit;
        if (max.X <= min.X || max.Y <= min.Y)
        {
            return;
        }
        // Corners on whole pixels, wherever the rect's edges fall: a rasterizer moves vertices onto a grid of its own, as coarse as a 16th of a pixel (Vulkan's minimum, and SwiftShader's), and interpolates from there, which would shift the shape and the texture in the quad.
        Vector2F quadMin = new Vector2F(MathF.Floor(min.X - AntiAliasMargin), MathF.Floor(min.Y - AntiAliasMargin));
        Vector2F quadMax = new Vector2F(MathF.Ceiling(max.X + AntiAliasMargin), MathF.Ceiling(max.Y + AntiAliasMargin));
        if (quadMax.X <= clip.Min.X || quadMin.X >= clip.Max.X || quadMax.Y <= clip.Min.Y || quadMin.Y >= clip.Max.Y)
        {
            return;
        }
        UiBatch batch = BatchFor(command.Texture, null, batches);
        Vector2F center = (min + max) / 2;
        Vector2F halfSize = (max - min) / 2;
        Color fill = command.Fill.Premultiply();
        Color border = command.Kind == DrawCommandKind.Box ? command.Border.Premultiply() : fill;
        Vector4F shape = new Vector4F(command.CornerRadius * scale, command.BorderWidth * scale, 0, 0);
        uint first = (uint)batch.Vertices.Count;
        for (int corner = 0; corner < 4; corner++)
        {
            Vector2F position = new Vector2F((corner & 1) == 0 ? quadMin.X : quadMax.X, (corner & 2) == 0 ? quadMin.Y : quadMax.Y);
            Vector2F uv;
            if (command.Kind == DrawCommandKind.Image)
            {
                // Extrapolated over the margin, so the texture stays put under the rect.
                Vector2F along = (position - min) / (max - min);
                uv = command.Uv.Min + along * command.Uv.Size;
            }
            else
            {
                uv = new Vector2F(0.5f, 0.5f);
            }
            batch.Vertices.Add(new VertexUi { Position = position, Local = position - center, HalfSize = halfSize, Uv = uv, Fill = fill, Border = border, Clip = clip, Shape = shape });
        }
        batch.Indices.AddRange([first, first + 2, first + 1, first + 1, first + 2, first + 3]);
    }

    // Each glyph's mask is drawn 1:1 in physical pixels at the run's size times the scale. Its origin maps through perUnit like any paint coordinate, then x rounds to the nearest quarter pixel (the subpixel offset the mask is rasterized at) and the baseline snaps to a pixel row, so a line's glyphs share one baseline.
    private static void EmitGlyphs(DrawCommand command, GlyphRun run, Vector2F origin, Vector2F perUnit, float scale, Rect2F clip, GlyphAtlas atlas, List<UiBatch> batches)
    {
        float pixelsPerEm = run.Size * scale;
        Color fill = command.Fill.Premultiply();
        Vector4F shape = new Vector4F(0, 0, 1, 0);
        float inversePage = 1f / AtlasPage.Size;
        foreach (TextGlyph glyph in run.Glyphs)
        {
            Vector2F at = origin + (command.Rect.Min + new Vector2F(glyph.X, glyph.Y)) * perUnit;
            float quarters = MathF.Floor(at.X * 4 + 0.5f);
            float baseX = MathF.Floor(quarters / 4);
            uint subpixel = (uint)(quarters - baseX * 4);
            float baseY = MathF.Floor(at.Y + 0.5f);
            if (atlas.Find(run.Fonts, glyph, pixelsPerEm, subpixel) is not GlyphSlot slot || slot.Page == null)
            {
                continue;
            }
            Vector2F min = new Vector2F(baseX + slot.Offset.X, baseY + slot.Offset.Y);
            Vector2F max = min + new Vector2F(slot.Texels.Size.X, slot.Texels.Size.Y);
            if (max.X <= clip.Min.X || min.X >= clip.Max.X || max.Y <= clip.Min.Y || min.Y >= clip.Max.Y)
            {
                continue;
            }
            UiBatch batch = BatchFor(null, slot.Page, batches);
            Vector2F center = (min + max) / 2;
            Vector2F halfSize = (max - min) / 2;
            Vector2F uvMin = new Vector2F(slot.Texels.Min.X, slot.Texels.Min.Y) * inversePage;
            Vector2F uvMax = new Vector2F(slot.Texels.Max.X, slot.Texels.Max.Y) * inversePage;
            uint first = (uint)batch.Vertices.Count;
            for (int corner = 0; corner < 4; corner++)
            {
                bool right = (corner & 1) != 0;
                bool bottom = (corner & 2) != 0;
                Vector2F position = new Vector2F(right ? max.X : min.X, bottom ? max.Y : min.Y);
                Vector2F uv = new Vector2F(right ? uvMax.X : uvMin.X, bottom ? uvMax.Y : uvMin.Y);
                batch.Vertices.Add(new VertexUi { Position = position, Local = position - center, HalfSize = halfSize, Uv = uv, Fill = fill, Border = fill, Clip = clip, Shape = shape });
            }
            batch.Indices.AddRange([first, first + 2, first + 1, first + 1, first + 2, first + 3]);
        }
    }

    private static UiBatch BatchFor(Texture? texture, AtlasPage? page, List<UiBatch> batches)
    {
        if (batches.Count > 0 && ReferenceEquals(batches[^1].Texture, texture) && ReferenceEquals(batches[^1].Page, page))
        {
            return batches[^1];
        }
        UiBatch batch = new UiBatch(texture, page);
        batches.Add(batch);
        return batch;
    }
}
