using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Buckminster.Rhl;
using Buckminster.Rll;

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
    // Corner radius, border width.
    public Vector2F Shape;

    public static VertexLayout CreateLayout()
    {
        return new VertexLayout(88,
        [
            new VertexElement("POSITION", 0, RenderVertexFormat.Float32x2, 0),
            new VertexElement("TEXCOORD", 0, RenderVertexFormat.Float32x2, 8),
            new VertexElement("TEXCOORD", 1, RenderVertexFormat.Float32x2, 16),
            new VertexElement("TEXCOORD", 2, RenderVertexFormat.Float32x2, 24),
            new VertexElement("COLOR", 0, RenderVertexFormat.Float32x4, 32),
            new VertexElement("COLOR", 1, RenderVertexFormat.Float32x4, 48),
            new VertexElement("TEXCOORD", 3, RenderVertexFormat.Float32x4, 64),
            new VertexElement("TEXCOORD", 4, RenderVertexFormat.Float32x2, 80),
        ]);
    }
}

// A run of consecutive draw commands that share a texture (null: none, drawn with a white one), drawn as one mesh.
internal sealed class UiBatch
{
    public UiBatch(Texture? texture)
    {
        Texture = texture;
    }

    public Texture? Texture { get; }
    public List<VertexUi> Vertices { get; } = new List<VertexUi>();
    public List<uint> Indices { get; } = new List<uint>();
}

// Gathers a painted root's draw lists into batches, in paint order: layers bottom first, each layer's root and then its popups in open order, each subtree parent before children. Commands are mapped from their node's logical rect onto its snapped physical rect, clipped by every clipping ancestor, and culled when wholly clipped. Pure: it needs no device.
internal static class UiGeometry
{
    // Quads extend a pixel past their rect on every side, so the shader's anti-aliased edge isn't cut off.
    private const float AntiAliasMargin = 1;

    public static List<UiBatch> Build(UiRoot root, Vector2F targetPixels)
    {
        List<UiBatch> batches = new List<UiBatch>();
        Rect2F target = new Rect2F(Vector2F.Zero, targetPixels);
        foreach (Node top in root.TopsInOrder())
        {
            Walk(top, target, batches);
        }
        return batches;
    }

    private static void Walk(Node node, Rect2F clip, List<UiBatch> batches)
    {
        if (!node.IsPlacedSelf)
        {
            return;
        }
        float scale = node.Root.Scale;
        Vector2F size = node.Size;
        Rect2F edges = node.PhysicalEdges();
        Vector2F origin = edges.Min;
        Vector2F extent = edges.Size;
        Vector2F perUnit = new Vector2F(size.X > 0 ? extent.X / size.X : scale, size.Y > 0 ? extent.Y / size.Y : scale);
        foreach (DrawCommand command in node.DrawList)
        {
            if (command.Texture != null && command.Texture.IsDisposed)
            {
                Log.ErrorOnce($"UI: node {node.Id} draws a texture that was disposed; that image is skipped until the node stops drawing it.", "ui", node);
                continue;
            }
            Emit(command, origin, perUnit, scale, clip, batches);
        }
        if (node.ClipsDescendants)
        {
            clip = new Rect2F(Vector2F.Max(clip.Min, edges.Min), Vector2F.Min(clip.Max, edges.Max));
            if (clip.Min.X >= clip.Max.X || clip.Min.Y >= clip.Max.Y)
            {
                return;
            }
        }
        foreach (Node child in node.ChildrenInPaintOrder)
        {
            Walk(child, clip, batches);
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
        Vector2F quadMin = min - Vector2F.One * AntiAliasMargin;
        Vector2F quadMax = max + Vector2F.One * AntiAliasMargin;
        if (quadMax.X <= clip.Min.X || quadMin.X >= clip.Max.X || quadMax.Y <= clip.Min.Y || quadMin.Y >= clip.Max.Y)
        {
            return;
        }
        UiBatch batch = BatchFor(command.Texture, batches);
        Vector2F center = (min + max) / 2;
        Vector2F halfSize = (max - min) / 2;
        Color fill = command.Fill.Premultiply();
        Color border = command.Kind == DrawCommandKind.Box ? command.Border.Premultiply() : fill;
        Vector2F shape = new Vector2F(command.CornerRadius * scale, command.BorderWidth * scale);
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

    private static UiBatch BatchFor(Texture? texture, List<UiBatch> batches)
    {
        if (batches.Count > 0 && ReferenceEquals(batches[^1].Texture, texture))
        {
            return batches[^1];
        }
        UiBatch batch = new UiBatch(texture);
        batches.Add(batch);
        return batch;
    }
}
