using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>A render pass of the RHL: draws made into it are kept, in the order made, and recorded into the caller's encoder by End. End ends only the pass; the caller finishes and submits the encoder. Hold it in a using: disposing a pass that was never ended abandons it, recording nothing, so an exception mid-pass leaves no half-drawn pass behind.</summary>
public sealed class Pass : IDisposable
{
    private readonly Renderer renderer;
    private readonly RenderCommandEncoder encoder;
    private readonly RenderTextureView target;
    private readonly RenderTextureFormat format;
    private readonly Color? clear;
    private readonly DepthTarget? depth;
    private readonly ModeRequest modes;
    private readonly List<DrawRecord> draws = new List<DrawRecord>();
    // Every draw's per-draw parameters, each at an offset aligned for a dynamic uniform binding; grown by doubling, and only its first parameterLength bytes are used.
    private byte[] parameters = new byte[Renderer.UniformAlignment * 16];
    private int parameterLength;
    // Transient meshes' vertex and index data, each mesh's start aligned to 4 bytes (WebGPU's buffer-offset and write granularity); grown by doubling, and only the first *Length bytes are used.
    private byte[] vertexArena = Array.Empty<byte>();
    private int vertexLength;
    private byte[] indexArena = Array.Empty<byte>();
    private int indexLength;
    private bool finished;
    // The scissor later draws record; null until set, which leaves the whole target.
    private Rect2I? scissor;

    internal Pass(Renderer renderer, RenderCommandEncoder encoder, RenderTextureView target, RenderTextureFormat format, Color? clear, DepthTarget? depth, ModeRequest modes)
    {
        this.renderer = renderer;
        this.encoder = encoder;
        this.target = target;
        this.format = format;
        this.clear = clear;
        this.depth = depth;
        this.modes = modes;
    }

    /// <summary>A mesh valid only in this pass, drawn as triangles by 16-bit indices: its data is copied now and uploaded with the pass's other transient meshes when the pass records, then released with the pass, so per-frame geometry needs no buffers of its own: each pass makes one vertex and one index buffer for all its transient meshes. Draw it through a <see cref="Drawable"/> like any mesh; drawing it in another pass, or after this one ends, throws.</summary>
    public Mesh CreateMeshTransient<T>(ReadOnlySpan<T> vertices, VertexLayout layout, ReadOnlySpan<ushort> indices) where T : unmanaged
    {
        return CreateTransient(vertices, layout, indices, RenderIndexFormat.Uint16);
    }

    /// <summary>A mesh valid only in this pass, drawn as triangles by 32-bit indices; see the 16-bit overload.</summary>
    public Mesh CreateMeshTransient<T>(ReadOnlySpan<T> vertices, VertexLayout layout, ReadOnlySpan<uint> indices) where T : unmanaged
    {
        return CreateTransient(vertices, layout, indices, RenderIndexFormat.Uint32);
    }

    private Mesh CreateTransient<TVertex, TIndex>(ReadOnlySpan<TVertex> vertices, VertexLayout layout, ReadOnlySpan<TIndex> indices, RenderIndexFormat indexFormat) where TVertex : unmanaged where TIndex : unmanaged
    {
        if (finished)
        {
            throw new InvalidOperationException("the pass has ended");
        }
        Mesh.Check(vertices, layout, indices);
        ulong vertexOffset = Append(ref vertexArena, ref vertexLength, MemoryMarshal.AsBytes(vertices));
        ulong indexOffset = Append(ref indexArena, ref indexLength, MemoryMarshal.AsBytes(indices));
        return Mesh.CreateTransient(renderer, this, vertices, layout, indices, indexFormat, vertexOffset, indexOffset);
    }

    private static ulong Append(ref byte[] arena, ref int length, ReadOnlySpan<byte> data)
    {
        int start = (length + 3) & ~3;
        int end = (start + data.Length + 3) & ~3;
        if (end > arena.Length)
        {
            Array.Resize(ref arena, Math.Max(end, Math.Max(1024, arena.Length * 2)));
        }
        arena.AsSpan(length, start - length).Clear();
        data.CopyTo(arena.AsSpan(start));
        arena.AsSpan(start + data.Length, end - start - data.Length).Clear();
        length = end;
        return (ulong)start;
    }

    /// <summary>Clips the draws made after it to <paramref name="rect"/>, in the target's pixels from its top-left, until it's set again; a pass starts unclipped. The rect must lie within the target, which WebGPU checks when the pass records (a device error past it).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The rect has a negative corner or a min past its max.</exception>
    public void SetScissor(Rect2I rect)
    {
        if (finished)
        {
            throw new InvalidOperationException("the pass has ended");
        }
        if (rect.Min.X < 0 || rect.Min.Y < 0 || rect.Max.X < rect.Min.X || rect.Max.Y < rect.Min.Y)
        {
            throw new ArgumentOutOfRangeException(nameof(rect), rect, "A scissor rect lies within the target: no negative corner, and its min not past its max.");
        }
        scissor = rect;
    }

    internal void Record(Drawable drawable, ReadOnlySpan<byte> drawParameters)
    {
        if (finished)
        {
            throw new InvalidOperationException("the pass has ended");
        }
        Material material = drawable.Material;
        Mesh mesh = drawable.Mesh;
        ShaderSet set = material.ShaderSet;
        if (set.Renderer != renderer || mesh.Renderer != renderer)
        {
            throw new ArgumentException("the drawable's material or mesh belongs to another renderer than the pass's", nameof(drawable));
        }
        if (mesh.TransientPass != null && mesh.TransientPass != this)
        {
            throw new InvalidOperationException($"{set.Document.Name}: the drawable's mesh is transient to another pass; a transient mesh can only be drawn in the pass that made it");
        }
        if (material.Released || mesh.Released)
        {
            throw new ObjectDisposedException(material.Released ? nameof(Material) : nameof(Mesh), $"{set.Document.Name}: the drawable's {(material.Released ? "material" : "mesh")} was disposed");
        }
        uint expected = set.DrawParameters?.Size ?? 0;
        if ((uint)drawParameters.Length != expected)
        {
            throw new ArgumentException(expected == 0 ? $"{set.Document.Name} has no per-draw parameters; draw it without any" : $"{set.Document.Name} takes {expected} bytes of per-draw parameters, but {drawParameters.Length} were given");
        }
        int shader = set.Select(modes);
        if (shader < 0)
        {
            // Logged once by Select; this draw has no shader to draw with.
            return;
        }
        RenderPipeline pipeline = set.Pipeline(shader, format, depth != null, mesh);
        uint offset = 0;
        if (expected > 0)
        {
            offset = (uint)parameterLength;
            int end = (int)((offset + expected + Renderer.UniformAlignment - 1) / Renderer.UniformAlignment * Renderer.UniformAlignment);
            if (end > parameters.Length)
            {
                Array.Resize(ref parameters, Math.Max(end, parameters.Length * 2));
            }
            drawParameters.CopyTo(parameters.AsSpan((int)offset));
            parameterLength = end;
        }
        draws.Add(new DrawRecord(set, pipeline, material.BindGroup(), mesh, offset, scissor));
    }

    /// <summary>Records the pass's draws into the encoder and ends the pass.</summary>
    public void End()
    {
        if (finished)
        {
            throw new InvalidOperationException("the pass has already ended or been abandoned");
        }
        finished = true;
        try
        {
            RecordInto();
        }
        finally
        {
            renderer.PassEnded();
        }
    }

    /// <summary>Abandons the pass if it was never ended, recording nothing; a no-op after End.</summary>
    public void Dispose()
    {
        if (finished)
        {
            return;
        }
        finished = true;
        draws.Clear();
        renderer.PassEnded();
    }

    private void RecordInto()
    {
        RenderBuffer? parameterBuffer = null;
        RenderBuffer? vertexBuffer = null;
        RenderBuffer? indexBuffer = null;
        Dictionary<ShaderSet, RenderBindGroup> drawGroups = new Dictionary<ShaderSet, RenderBindGroup>();
        try
        {
            if (parameterLength > 0)
            {
                parameterBuffer = renderer.Device.CreateBuffer(new RenderBufferDescriptor { Size = (ulong)parameterLength, Usage = RenderBufferUsage.Uniform | RenderBufferUsage.CopyDst });
                renderer.Device.Queue.WriteBuffer(parameterBuffer, 0, (ReadOnlySpan<byte>)parameters.AsSpan(0, parameterLength));
            }
            // Each pass uploads its own arenas into buffers of its own: queue writes all run before the caller's submit, so passes sharing one buffer would all read the last pass's data.
            if (vertexLength > 0)
            {
                vertexBuffer = renderer.Device.CreateBuffer(new RenderBufferDescriptor { Size = (ulong)vertexLength, Usage = RenderBufferUsage.Vertex | RenderBufferUsage.CopyDst });
                renderer.Device.Queue.WriteBuffer(vertexBuffer, 0, (ReadOnlySpan<byte>)vertexArena.AsSpan(0, vertexLength));
                indexBuffer = renderer.Device.CreateBuffer(new RenderBufferDescriptor { Size = (ulong)indexLength, Usage = RenderBufferUsage.Index | RenderBufferUsage.CopyDst });
                renderer.Device.Queue.WriteBuffer(indexBuffer, 0, (ReadOnlySpan<byte>)indexArena.AsSpan(0, indexLength));
            }
            using RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
            {
                ColorAttachments = [new RenderPassColorAttachment { View = target, LoadOp = clear == null ? RenderLoadOp.Load : RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = clear }],
                DepthStencilAttachment = depth == null ? null : new RenderPassDepthStencilAttachment { View = depth.View!, DepthLoadOp = RenderLoadOp.Clear, DepthStoreOp = RenderStoreOp.Store, DepthClearValue = 1.0f },
            });
            // What's bound, so a draw sets only what changed since the last.
            RenderPipeline? boundPipeline = null;
            RenderBindGroup? boundMaterial = null;
            ShaderSet? boundDrawSet = null;
            Mesh? boundMesh = null;
            Rect2I? boundScissor = null;
            foreach (DrawRecord draw in draws)
            {
                // A draw's scissor is null only before the first SetScissor, so every draw after one carries one.
                if (draw.Scissor is Rect2I clip && clip != boundScissor)
                {
                    pass.SetScissorRect((uint)clip.Min.X, (uint)clip.Min.Y, (uint)(clip.Max.X - clip.Min.X), (uint)(clip.Max.Y - clip.Min.Y));
                    boundScissor = clip;
                }
                if (!ReferenceEquals(boundPipeline, draw.Pipeline))
                {
                    pass.SetPipeline(draw.Pipeline);
                    boundPipeline = draw.Pipeline;
                }
                if (!ReferenceEquals(boundMaterial, draw.MaterialGroup))
                {
                    pass.SetBindGroup(ShaderSet.GroupMaterial, draw.MaterialGroup);
                    boundMaterial = draw.MaterialGroup;
                }
                if (!drawGroups.TryGetValue(draw.Set, out RenderBindGroup? drawGroup))
                {
                    drawGroup = DrawGroup(draw.Set, parameterBuffer);
                    drawGroups[draw.Set] = drawGroup;
                }
                // The dynamic offset changes every draw; a set without per-draw parameters binds its empty group once.
                if (draw.Set.DrawParameters != null)
                {
                    pass.SetBindGroup(ShaderSet.GroupDraw, drawGroup, [draw.ParameterOffset]);
                    boundDrawSet = null;
                }
                else if (boundDrawSet != draw.Set)
                {
                    pass.SetBindGroup(ShaderSet.GroupDraw, drawGroup);
                    boundDrawSet = draw.Set;
                }
                if (!ReferenceEquals(boundMesh, draw.Mesh))
                {
                    if (draw.Mesh.TransientPass != null)
                    {
                        pass.SetVertexBuffer(0, vertexBuffer!, draw.Mesh.VertexOffset, draw.Mesh.VertexBytes);
                        pass.SetIndexBuffer(indexBuffer!, draw.Mesh.IndexFormat, draw.Mesh.IndexOffset, draw.Mesh.IndexBytes);
                    }
                    else
                    {
                        pass.SetVertexBuffer(0, draw.Mesh.Vertices!);
                        pass.SetIndexBuffer(draw.Mesh.Indices!, draw.Mesh.IndexFormat);
                    }
                    boundMesh = draw.Mesh;
                }
                pass.DrawIndexed(draw.Mesh.IndexCount);
            }
            pass.End();
        }
        finally
        {
            // Recorded commands keep what they use alive until they've run, so the pass's own objects are released now.
            foreach (RenderBindGroup group in drawGroups.Values)
            {
                group.Destroy();
            }
            parameterBuffer?.Destroy();
            vertexBuffer?.Destroy();
            indexBuffer?.Destroy();
        }
    }

    private RenderBindGroup DrawGroup(ShaderSet set, RenderBuffer? parameterBuffer)
    {
        ShaderSetDocument.ResourceInfo? drawParameters = set.DrawParameters;
        if (drawParameters == null)
        {
            return renderer.Device.CreateBindGroup(new RenderBindGroupDescriptor { Layout = set.DrawLayout, Entries = [] });
        }
        return renderer.Device.CreateBindGroup(new RenderBindGroupDescriptor { Layout = set.DrawLayout, Entries = [new RenderBindGroupEntry { Binding = drawParameters.Binding, Buffer = parameterBuffer!, Size = drawParameters.Size }] });
    }

    private readonly record struct DrawRecord(ShaderSet Set, RenderPipeline Pipeline, RenderBindGroup MaterialGroup, Mesh Mesh, uint ParameterOffset, Rect2I? Scissor);
}
