using System;
using System.Collections.Generic;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>A render pass of the RHL: draws made into it are kept, in the order made, and recorded into the caller's encoder by End. End ends only the pass; the caller finishes and submits the encoder. Hold it in a using: disposing a pass that was never ended abandons it, recording nothing, so an exception mid-pass leaves no half-drawn pass behind.</summary>
public sealed class Pass : IDisposable
{
    private readonly Renderer renderer;
    private readonly RenderCommandEncoder encoder;
    private readonly RenderTextureView target;
    private readonly RenderTextureFormat format;
    private readonly RenderColor? clear;
    private readonly DepthTarget? depth;
    private readonly ModeRequest modes;
    private readonly List<DrawRecord> draws = new List<DrawRecord>();
    // Every draw's per-draw parameters, each at an offset aligned for a dynamic uniform binding; grown by doubling, and only its first parameterLength bytes are used.
    private byte[] parameters = new byte[Renderer.UniformAlignment * 16];
    private int parameterLength;
    private bool finished;

    internal Pass(Renderer renderer, RenderCommandEncoder encoder, RenderTextureView target, RenderTextureFormat format, RenderColor? clear, DepthTarget? depth, ModeRequest modes)
    {
        this.renderer = renderer;
        this.encoder = encoder;
        this.target = target;
        this.format = format;
        this.clear = clear;
        this.depth = depth;
        this.modes = modes;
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
        draws.Add(new DrawRecord(set, pipeline, material.BindGroup(), mesh, offset));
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
        Dictionary<ShaderSet, RenderBindGroup> drawGroups = new Dictionary<ShaderSet, RenderBindGroup>();
        try
        {
            if (parameterLength > 0)
            {
                parameterBuffer = renderer.Device.CreateBuffer(new RenderBufferDescriptor { Size = (ulong)parameterLength, Usage = RenderBufferUsage.Uniform | RenderBufferUsage.CopyDst });
                renderer.Device.Queue.WriteBuffer(parameterBuffer, 0, (ReadOnlySpan<byte>)parameters.AsSpan(0, parameterLength));
            }
            using RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
            {
                ColorAttachments = [new RenderPassColorAttachment { View = target, LoadOp = clear == null ? RenderLoadOp.Load : RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = clear ?? new RenderColor() }],
                DepthStencilAttachment = depth == null ? null : new RenderPassDepthStencilAttachment { View = depth.View, DepthLoadOp = RenderLoadOp.Clear, DepthStoreOp = RenderStoreOp.Store, DepthClearValue = 1.0f },
            });
            // What's bound, so a draw sets only what changed since the last.
            RenderPipeline? boundPipeline = null;
            RenderBindGroup? boundMaterial = null;
            ShaderSet? boundDrawSet = null;
            Mesh? boundMesh = null;
            foreach (DrawRecord draw in draws)
            {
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
                    pass.SetVertexBuffer(0, draw.Mesh.Vertices);
                    pass.SetIndexBuffer(draw.Mesh.Indices, draw.Mesh.IndexFormat);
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

    private readonly record struct DrawRecord(ShaderSet Set, RenderPipeline Pipeline, RenderBindGroup MaterialGroup, Mesh Mesh, uint ParameterOffset);
}
