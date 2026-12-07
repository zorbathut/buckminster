using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Buckminster.Rhl;
using Buckminster.Rll;

namespace Buckminster.Ui;

// One vertex of the UI shader set (src/ui/hlsl/ui.hlsl), in physical pixels of the target, y down. Every vertex of a quad carries the whole command (its rect's half size and the pixel's offset from the rect's centre, its colours and shape), so the fragment shader computes a rounded box's coverage and border from a signed distance, and its clip from the pixel's position.
[StructLayout(LayoutKind.Sequential)]
internal struct VertexUi
{
    public Vector2 Position;
    public Vector2 Local;
    public Vector2 HalfSize;
    public Vector2 Uv;
    public Vector4 Fill;
    public Vector4 Border;
    // Left, top, right, bottom.
    public Vector4 Clip;
    // Corner radius, border width.
    public Vector2 Shape;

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

    public static List<UiBatch> Build(UiRoot root, Vector2 targetPixels)
    {
        List<UiBatch> batches = new List<UiBatch>();
        Vector4 target = new Vector4(0, 0, targetPixels.X, targetPixels.Y);
        foreach (Node top in root.TopsInOrder())
        {
            Walk(top, target, batches);
        }
        return batches;
    }

    private static void Walk(Node node, Vector4 clip, List<UiBatch> batches)
    {
        if (!node.IsPlacedSelf)
        {
            return;
        }
        float scale = node.Root.Scale;
        Vector2 size = node.Size;
        Vector4 edges = node.PhysicalEdges();
        (float left, float top, float right, float bottom) = (edges.X, edges.Y, edges.Z, edges.W);
        Vector2 origin = new Vector2(left, top);
        Vector2 perUnit = new Vector2(size.X > 0 ? (right - left) / size.X : scale, size.Y > 0 ? (bottom - top) / size.Y : scale);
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
            clip = new Vector4(MathF.Max(clip.X, left), MathF.Max(clip.Y, top), MathF.Min(clip.Z, right), MathF.Min(clip.W, bottom));
            if (clip.X >= clip.Z || clip.Y >= clip.W)
            {
                return;
            }
        }
        foreach (Node child in node.ChildrenInPaintOrder)
        {
            Walk(child, clip, batches);
        }
    }

    private static void Emit(DrawCommand command, Vector2 origin, Vector2 perUnit, float scale, Vector4 clip, List<UiBatch> batches)
    {
        Vector2 min = origin + command.Rect.Position * perUnit;
        Vector2 max = origin + (command.Rect.Position + command.Rect.Size) * perUnit;
        if (max.X <= min.X || max.Y <= min.Y)
        {
            return;
        }
        Vector2 quadMin = min - new Vector2(AntiAliasMargin);
        Vector2 quadMax = max + new Vector2(AntiAliasMargin);
        if (quadMax.X <= clip.X || quadMin.X >= clip.Z || quadMax.Y <= clip.Y || quadMin.Y >= clip.W)
        {
            return;
        }
        UiBatch batch = BatchFor(command.Texture, batches);
        Vector2 center = (min + max) / 2;
        Vector2 halfSize = (max - min) / 2;
        Vector4 fill = ToVector(command.Fill);
        Vector4 border = command.Kind == DrawCommandKind.Box ? ToVector(command.Border) : fill;
        Vector2 shape = new Vector2(command.CornerRadius * scale, command.BorderWidth * scale);
        uint first = (uint)batch.Vertices.Count;
        for (int corner = 0; corner < 4; corner++)
        {
            Vector2 position = new Vector2((corner & 1) == 0 ? quadMin.X : quadMax.X, (corner & 2) == 0 ? quadMin.Y : quadMax.Y);
            Vector2 uv;
            if (command.Kind == DrawCommandKind.Image)
            {
                // Extrapolated over the margin, so the texture stays put under the rect.
                Vector2 along = (position - min) / (max - min);
                uv = command.Uv.Position + along * command.Uv.Size;
            }
            else
            {
                uv = new Vector2(0.5f, 0.5f);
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

    private static Vector4 ToVector(Color color)
    {
        return new Vector4(color.R, color.G, color.B, color.A);
    }
}
