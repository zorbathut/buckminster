using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Rll;
using NUnit.Framework;

namespace Buckminster.Tests;

// What a draw reads and how it lands: indexed draws, bind groups with dynamic offsets, uploaded and sampled textures, the depth test and blending. Each checks exact pixels; colors are 0 or 1 per channel (or a known blend), so they survive the sRGB encode exactly.
[TestFixture]
[RequiresGpu]
public class RenderBindingTests
{
    private const RenderTextureFormat TargetFormat = RenderTextureFormat.Rgba8UnormSrgb;
    private const RenderTextureFormat DepthFormat = RenderTextureFormat.Depth32Float;
    // WebGPU's minimum uniform dynamic-offset alignment, which every adapter supports.
    private const uint UniformStride = 256;

    private sealed class Rig : IDisposable
    {
        public required RenderDevice Device { get; init; }
        public required RenderShaderModule Module { get; init; }
        public required RenderBindGroupLayout TintLayout { get; init; }
        public required RenderBuffer Tints { get; init; }
        public required RenderBindGroup TintGroup { get; init; }

        public void Dispose()
        {
            TintGroup.Destroy();
            Tints.Destroy();
            TintLayout.Destroy();
            Module.Destroy();
        }
    }

    // The tint uniform buffer holds one color per 256-byte slot, read through one bind group at a dynamic offset.
    private static Rig MakeRig(RenderDevice device, params float[][] tints)
    {
        RenderShaderModule module = device.CreateShaderModule(new RenderShaderModuleDescriptor { Code = ShaderBindings.Wgsl });
        RenderBindGroupLayout layout = device.CreateBindGroupLayout(new RenderBindGroupLayoutDescriptor
        {
            Entries = [new RenderBindGroupLayoutEntry { Binding = 0, Visibility = RenderShaderStage.Fragment, Buffer = new RenderBufferBindingLayout { HasDynamicOffset = true, MinBindingSize = 16 } }],
        });
        RenderBuffer buffer = device.CreateBuffer(new RenderBufferDescriptor { Size = UniformStride * (ulong)tints.Length, Usage = RenderBufferUsage.Uniform | RenderBufferUsage.CopyDst });
        for (int index = 0; index < tints.Length; index++)
        {
            device.Queue.WriteBuffer(buffer, (ulong)index * UniformStride, tints[index]);
        }
        RenderBindGroup group = device.CreateBindGroup(new RenderBindGroupDescriptor
        {
            Layout = layout,
            Entries = [new RenderBindGroupEntry { Binding = 0, Buffer = buffer, Size = 16 }],
        });
        return new Rig { Device = device, Module = module, TintLayout = layout, Tints = buffer, TintGroup = group };
    }

    private static RenderVertexBufferLayout Positions()
    {
        return new RenderVertexBufferLayout { ArrayStride = 3 * sizeof(float), Attributes = [new RenderVertexAttribute { Format = RenderVertexFormat.Float32x3, Offset = 0, ShaderLocation = 0 }] };
    }

    // A tint pipeline over float3 positions, with an explicit layout so the rig's bind group fits it.
    private static RenderPipeline TintPipeline(Rig rig, RenderBlendState? blend = null, RenderDepthStencilState? depth = null)
    {
        RenderPipelineLayout layout = rig.Device.CreatePipelineLayout(new RenderPipelineLayoutDescriptor { BindGroupLayouts = [rig.TintLayout] });
        RenderPipeline pipeline = rig.Device.CreateRenderPipeline(new RenderPipelineDescriptor
        {
            Layout = layout,
            Vertex = new RenderVertexState { Module = rig.Module, EntryPoint = ShaderBindings.VsPosition, Buffers = [Positions()] },
            DepthStencil = depth,
            Fragment = new RenderFragmentState { Module = rig.Module, EntryPoint = ShaderBindings.FsTint, Targets = [new RenderColorTargetState { Format = TargetFormat, Blend = blend }] },
        });
        layout.Destroy();
        return pipeline;
    }

    private static RenderBuffer Upload<T>(RenderDevice device, RenderBufferUsage usage, T[] data) where T : unmanaged
    {
        ulong size = (ulong)(data.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>());
        RenderBuffer buffer = device.CreateBuffer(new RenderBufferDescriptor { Size = size, Usage = usage | RenderBufferUsage.CopyDst });
        device.Queue.WriteBuffer(buffer, 0, data);
        return buffer;
    }

    private static RenderTexture Target(RenderDevice device, uint width, uint height)
    {
        return device.CreateTexture(new RenderTextureDescriptor { Width = width, Height = height, Format = TargetFormat, Usage = RenderTextureUsage.RenderAttachment | RenderTextureUsage.CopySrc });
    }

    // Records one pass clearing the target (and the depth view, when given, to 1) and submits it.
    private static void Render(RenderDevice device, RenderTexture target, RenderTextureView? depth, Action<RenderPassEncoder> draw)
    {
        using RenderTextureView view = target.CreateView();
        RenderCommandEncoder encoder = device.CreateCommandEncoder();
        RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = view, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = Color.Linear(0f, 0f, 0f, 1.0f) }],
            DepthStencilAttachment = depth == null ? null : new RenderPassDepthStencilAttachment { View = depth, DepthLoadOp = RenderLoadOp.Clear, DepthStoreOp = RenderStoreOp.Discard },
        });
        draw(pass);
        pass.End();
        device.Queue.Submit([encoder.Finish()]);
    }

    private static void AssertPixel(byte[] pixels, uint width, uint x, uint y, byte r, byte g, byte b, int tolerance = 0)
    {
        int at = (int)((y * width + x) * 4);
        byte[] actual = [pixels[at], pixels[at + 1], pixels[at + 2]];
        Assert.That(Math.Abs(actual[0] - r) <= tolerance && Math.Abs(actual[1] - g) <= tolerance && Math.Abs(actual[2] - b) <= tolerance, $"pixel ({x}, {y}) is ({actual[0]}, {actual[1]}, {actual[2]}), expected ({r}, {g}, {b}) within {tolerance}");
    }

    // Two quads from one vertex buffer by base vertex, each tinted from its own slot of one uniform buffer by dynamic offset.
    [Test]
    public async Task DrawIndexed_WithDynamicOffsets_TintsEachDrawFromItsOwnSlot()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        byte[] pixels;
        // Everything the test made is destroyed before it settles, so the settle sees every call's report.
        {
            using Rig rig = MakeRig(device, [1f, 0f, 0f, 1f], [0f, 0f, 1f, 1f]);
            using RenderPipeline pipeline = TintPipeline(rig);
            float[] vertices =
            {
                -1f, 1f, 0.5f, 0f, 1f, 0.5f, -1f, -1f, 0.5f, 0f, -1f, 0.5f,
                0f, 1f, 0.5f, 1f, 1f, 0.5f, 0f, -1f, 0.5f, 1f, -1f, 0.5f,
            };
            using RenderBuffer vertexBuffer = Upload(device, RenderBufferUsage.Vertex, vertices);
            using RenderBuffer indexBuffer = Upload(device, RenderBufferUsage.Index, new ushort[] { 0, 2, 1, 1, 2, 3 });
            using RenderTexture texture = Target(device, 8, 4);
            Render(device, texture, null, pass =>
            {
                pass.SetPipeline(pipeline);
                pass.SetVertexBuffer(0, vertexBuffer);
                pass.SetIndexBuffer(indexBuffer, RenderIndexFormat.Uint16);
                pass.SetBindGroup(0, rig.TintGroup, [0]);
                pass.DrawIndexed(6);
                pass.SetBindGroup(0, rig.TintGroup, [UniformStride]);
                pass.DrawIndexed(6, baseVertex: 4);
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, texture);
        }
        await RenderTest.Settle(context, demesne);
        for (uint y = 0; y < 4; y++)
        {
            for (uint x = 0; x < 8; x++)
            {
                if (x < 4)
                {
                    AssertPixel(pixels, 8, x, y, 255, 0, 0);
                }
                else
                {
                    AssertPixel(pixels, 8, x, y, 0, 0, 255);
                }
            }
        }
    }

    // A write short of its region, or with rows narrower than their texels, is refused at the call on every host; WebGPU's own validation would reach the browser only later.
    [Test]
    public async Task WriteTexture_TooFewBytes_IsRefusedAtTheCall()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        {
            using RenderTexture image = device.CreateTexture(new RenderTextureDescriptor { Width = 2, Height = 2, Format = RenderTextureFormat.Rgba8Unorm, Usage = RenderTextureUsage.TextureBinding | RenderTextureUsage.CopyDst });
            RenderTexelCopyTextureInfo destination = new RenderTexelCopyTextureInfo { Texture = image, Origin = new RenderOrigin3D() };
            RenderExtent3D whole = new RenderExtent3D { Width = 2, Height = 2 };
            InvalidOperationException shortData = Assert.Throws<InvalidOperationException>(() => device.Queue.WriteTexture(destination, new byte[15], new RenderTexelCopyBufferLayout { BytesPerRow = 8 }, whole))!;
            Assert.That(shortData.Message, Does.Contain("needs 16 bytes"));
            Assert.Throws<InvalidOperationException>(() => device.Queue.WriteTexture(destination, new byte[16], new RenderTexelCopyBufferLayout { BytesPerRow = 4 }, whole));
            device.Queue.WriteTexture(destination, new byte[16], new RenderTexelCopyBufferLayout { BytesPerRow = 8 }, whole);
        }
        await RenderTest.Settle(context, demesne);
    }

    // Draws the whole of `image` over the whole of `target` through a sampler of `sampling`.
    private static void DrawTextured(RenderDevice device, RenderTexture image, RenderSamplerDescriptor sampling, RenderTexture target)
    {
        using RenderShaderModule module = device.CreateShaderModule(new RenderShaderModuleDescriptor { Code = ShaderBindings.Wgsl });
        using RenderTextureView imageView = image.CreateView();
        using RenderSampler sampler = device.CreateSampler(sampling);
        using RenderBindGroupLayout layout = device.CreateBindGroupLayout(new RenderBindGroupLayoutDescriptor
        {
            Entries =
            [
                new RenderBindGroupLayoutEntry { Binding = 0, Visibility = RenderShaderStage.Fragment, Texture = new RenderTextureBindingLayout() },
                new RenderBindGroupLayoutEntry { Binding = 1, Visibility = RenderShaderStage.Fragment, Sampler = new RenderSamplerBindingLayout() },
            ],
        });
        using RenderBindGroup group = device.CreateBindGroup(new RenderBindGroupDescriptor
        {
            Layout = layout,
            Entries = [new RenderBindGroupEntry { Binding = 0, TextureView = imageView }, new RenderBindGroupEntry { Binding = 1, Sampler = sampler }],
        });
        // Group 0 is the tint, unused by this pipeline; WebGPU still wants a layout there, and an empty one fits.
        using RenderBindGroupLayout empty = device.CreateBindGroupLayout(new RenderBindGroupLayoutDescriptor { Entries = [] });
        using RenderPipelineLayout pipelineLayout = device.CreatePipelineLayout(new RenderPipelineLayoutDescriptor { BindGroupLayouts = [empty, layout] });
        using RenderPipeline pipeline = device.CreateRenderPipeline(new RenderPipelineDescriptor
        {
            Layout = pipelineLayout,
            Vertex = new RenderVertexState
            {
                Module = module,
                EntryPoint = ShaderBindings.VsTextured,
                Buffers =
                [
                    new RenderVertexBufferLayout
                    {
                        ArrayStride = 4 * sizeof(float),
                        Attributes =
                        [
                            new RenderVertexAttribute { Format = RenderVertexFormat.Float32x2, Offset = 0, ShaderLocation = 0 },
                            new RenderVertexAttribute { Format = RenderVertexFormat.Float32x2, Offset = 2 * sizeof(float), ShaderLocation = 1 },
                        ],
                    },
                ],
            },
            Fragment = new RenderFragmentState { Module = module, EntryPoint = ShaderBindings.FsTextured, Targets = [new RenderColorTargetState { Format = TargetFormat }] },
        });
        float[] vertices = { -1f, 1f, 0f, 0f, 1f, 1f, 1f, 0f, -1f, -1f, 0f, 1f, 1f, -1f, 1f, 1f };
        using RenderBuffer vertexBuffer = Upload(device, RenderBufferUsage.Vertex, vertices);
        using RenderBuffer indexBuffer = Upload(device, RenderBufferUsage.Index, new uint[] { 0, 2, 1, 1, 2, 3 });
        using RenderBindGroup emptyGroup = device.CreateBindGroup(new RenderBindGroupDescriptor { Layout = empty, Entries = [] });
        Render(device, target, null, pass =>
        {
            pass.SetPipeline(pipeline);
            pass.SetVertexBuffer(0, vertexBuffer);
            pass.SetIndexBuffer(indexBuffer, RenderIndexFormat.Uint32);
            pass.SetBindGroup(0, emptyGroup);
            pass.SetBindGroup(1, group);
            pass.DrawIndexed(6);
        });
    }

    // A 3x2 texture uploaded with a padded row stride, then one texel overwritten at a non-zero origin, sampled nearest across a 6x4 target: each texel covers 2x2 pixels, row 0 on top.
    [Test]
    public async Task WriteTexture_SampledNearest_LandsEachTexelInPlace()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        byte[] pixels;
        // Everything the test made is destroyed before it settles, so the settle sees every call's report.
        {
            using RenderTexture image = device.CreateTexture(new RenderTextureDescriptor { Width = 3, Height = 2, Format = RenderTextureFormat.Rgba8Unorm, Usage = RenderTextureUsage.TextureBinding | RenderTextureUsage.CopyDst });
            // Rows 16 bytes apart, 4 bytes of padding after each row's 3 texels: red, green, blue over white, black, red.
            byte[] texels =
            {
                255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 9, 9, 9, 9,
                255, 255, 255, 255, 0, 0, 0, 255, 255, 0, 0, 255, 9, 9, 9, 9,
            };
            device.Queue.WriteTexture(new RenderTexelCopyTextureInfo { Texture = image, Origin = new RenderOrigin3D() }, texels, new RenderTexelCopyBufferLayout { BytesPerRow = 16 }, new RenderExtent3D { Width = 3, Height = 2 });
            // Bottom-right texel, red, becomes green.
            device.Queue.WriteTexture(new RenderTexelCopyTextureInfo { Texture = image, Origin = new RenderOrigin3D { X = 2, Y = 1 } }, new byte[] { 0, 255, 0, 255 }, new RenderTexelCopyBufferLayout(), new RenderExtent3D { Width = 1 });
            using RenderTexture texture = Target(device, 6, 4);
            DrawTextured(device, image, new RenderSamplerDescriptor(), texture);
            pixels = await RenderTest.ReadRgba8(context, demesne, texture);
        }
        await RenderTest.Settle(context, demesne);
        AssertPixel(pixels, 6, 0, 0, 255, 0, 0);
        AssertPixel(pixels, 6, 2, 0, 0, 255, 0);
        AssertPixel(pixels, 6, 4, 0, 0, 0, 255);
        AssertPixel(pixels, 6, 0, 2, 255, 255, 255);
        AssertPixel(pixels, 6, 2, 2, 0, 0, 0);
        AssertPixel(pixels, 6, 5, 3, 0, 255, 0);
    }

    // Two mip levels, 4x4 red and 2x2 green, each written by its number: drawn at the second's size that one shows, and drawn between the two sizes a nearest mip filter shows the nearer, a linear one a blend of both.
    [Test]
    public async Task MipLevels_ShowByTheSizeDrawn_AndBlendOnlyThroughALinearMipFilter()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        List<byte[]> drawn = new List<byte[]>();
        {
            using RenderTexture image = device.CreateTexture(new RenderTextureDescriptor { Width = 4, Height = 4, MipLevelCount = 2, Format = RenderTextureFormat.Rgba8Unorm, Usage = RenderTextureUsage.TextureBinding | RenderTextureUsage.CopyDst });
            byte[][] colors = [[255, 0, 0, 255], [0, 255, 0, 255]];
            for (uint level = 0; level < 2; level++)
            {
                uint side = 4u >> (int)level;
                byte[] texels = new byte[side * side * 4];
                for (int at = 0; at < texels.Length; at++)
                {
                    texels[at] = colors[level][at % 4];
                }
                device.Queue.WriteTexture(new RenderTexelCopyTextureInfo { Texture = image, MipLevel = level, Origin = new RenderOrigin3D() }, texels, new RenderTexelCopyBufferLayout { BytesPerRow = side * 4 }, new RenderExtent3D { Width = side, Height = side });
            }
            foreach ((uint size, RenderMipmapFilterMode filter) in new[] { (2u, RenderMipmapFilterMode.Nearest), (3u, RenderMipmapFilterMode.Nearest), (3u, RenderMipmapFilterMode.Linear) })
            {
                using RenderTexture target = Target(device, size, size);
                DrawTextured(device, image, new RenderSamplerDescriptor { MipmapFilter = filter }, target);
                drawn.Add(await RenderTest.ReadRgba8(context, demesne, target));
            }
        }
        await RenderTest.Settle(context, demesne);
        AssertPixel(drawn[0], 2, 1, 1, 0, 255, 0);
        AssertPixel(drawn[1], 3, 1, 1, 255, 0, 0);
        Assert.That(drawn[2][0], Is.InRange(20, 235), "red, blended");
        Assert.That(drawn[2][1], Is.InRange(20, 235), "green, blended");
    }

    // With a Less depth test, a far quad drawn after a near one stays hidden, and a nearer one drawn last shows.
    [Test]
    public async Task DepthTest_Less_KeepsTheNearestRegardlessOfOrder()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        byte[] pixels;
        // Everything the test made is destroyed before it settles, so the settle sees every call's report.
        {
            using Rig rig = MakeRig(device, [1f, 0f, 0f, 1f], [0f, 1f, 0f, 1f], [0f, 0f, 1f, 1f]);
            using RenderPipeline pipeline = TintPipeline(rig, depth: new RenderDepthStencilState { Format = DepthFormat, DepthWriteEnabled = true, DepthCompare = RenderCompareFunction.Less });
            float[] vertices =
            {
                // Full quad at depth 0.25 (near), full quad at 0.75 (far), left-half quad at 0.1 (nearest).
                -1f, 1f, 0.25f, 1f, 1f, 0.25f, -1f, -1f, 0.25f, 1f, -1f, 0.25f,
                -1f, 1f, 0.75f, 1f, 1f, 0.75f, -1f, -1f, 0.75f, 1f, -1f, 0.75f,
                -1f, 1f, 0.1f, 0f, 1f, 0.1f, -1f, -1f, 0.1f, 0f, -1f, 0.1f,
            };
            using RenderBuffer vertexBuffer = Upload(device, RenderBufferUsage.Vertex, vertices);
            using RenderBuffer indexBuffer = Upload(device, RenderBufferUsage.Index, new ushort[] { 0, 2, 1, 1, 2, 3 });
            using RenderTexture depth = device.CreateTexture(new RenderTextureDescriptor { Width = 4, Height = 4, Format = DepthFormat, Usage = RenderTextureUsage.RenderAttachment });
            using RenderTextureView depthView = depth.CreateView();
            using RenderTexture texture = Target(device, 4, 4);
            Render(device, texture, depthView, pass =>
            {
                pass.SetPipeline(pipeline);
                pass.SetVertexBuffer(0, vertexBuffer);
                pass.SetIndexBuffer(indexBuffer, RenderIndexFormat.Uint16);
                for (uint quad = 0; quad < 3; quad++)
                {
                    pass.SetBindGroup(0, rig.TintGroup, [quad * UniformStride]);
                    pass.DrawIndexed(6, baseVertex: (int)(quad * 4));
                }
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, texture);
        }
        await RenderTest.Settle(context, demesne);
        AssertPixel(pixels, 4, 0, 1, 0, 0, 255);
        AssertPixel(pixels, 4, 3, 1, 255, 0, 0);
    }

    // A full-target quad drawn under a scissor rect lands only inside the rect; the clear stays outside it.
    [Test]
    public async Task ScissorRect_ClipsADrawToTheRect()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        byte[] pixels;
        {
            using Rig rig = MakeRig(device, [1f, 0f, 0f, 1f]);
            using RenderPipeline pipeline = TintPipeline(rig);
            float[] vertices = { -1f, 1f, 0.5f, 1f, 1f, 0.5f, -1f, -1f, 0.5f, 1f, -1f, 0.5f };
            using RenderBuffer vertexBuffer = Upload(device, RenderBufferUsage.Vertex, vertices);
            using RenderBuffer indexBuffer = Upload(device, RenderBufferUsage.Index, new ushort[] { 0, 2, 1, 1, 2, 3 });
            using RenderTexture texture = Target(device, 4, 4);
            Render(device, texture, null, pass =>
            {
                pass.SetPipeline(pipeline);
                pass.SetVertexBuffer(0, vertexBuffer);
                pass.SetIndexBuffer(indexBuffer, RenderIndexFormat.Uint16);
                pass.SetBindGroup(0, rig.TintGroup, [0]);
                pass.SetScissorRect(1, 2, 2, 1);
                pass.DrawIndexed(6);
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, texture);
        }
        await RenderTest.Settle(context, demesne);
        for (uint y = 0; y < 4; y++)
        {
            for (uint x = 0; x < 4; x++)
            {
                bool inside = x >= 1 && x < 3 && y == 2;
                AssertPixel(pixels, 4, x, y, inside ? (byte)255 : (byte)0, 0, 0);
            }
        }
    }

    // Source-over alpha blending: half-transparent white over opaque black is linear 0.5, stored sRGB-encoded.
    [Test]
    public async Task Blend_SourceOver_MixesByAlpha()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        byte[] pixels;
        // Everything the test made is destroyed before it settles, so the settle sees every call's report.
        {
            using Rig rig = MakeRig(device, [1f, 1f, 1f, 0.5f]);
            RenderBlendState sourceOver = new RenderBlendState
            {
                Color = new RenderBlendComponent { SrcFactor = RenderBlendFactor.SrcAlpha, DstFactor = RenderBlendFactor.OneMinusSrcAlpha },
                Alpha = new RenderBlendComponent { SrcFactor = RenderBlendFactor.One, DstFactor = RenderBlendFactor.OneMinusSrcAlpha },
            };
            using RenderPipeline pipeline = TintPipeline(rig, blend: sourceOver);
            float[] vertices = { -1f, 1f, 0.5f, 1f, 1f, 0.5f, -1f, -1f, 0.5f, 1f, -1f, 0.5f };
            using RenderBuffer vertexBuffer = Upload(device, RenderBufferUsage.Vertex, vertices);
            using RenderBuffer indexBuffer = Upload(device, RenderBufferUsage.Index, new ushort[] { 0, 2, 1, 1, 2, 3 });
            using RenderTexture texture = Target(device, 2, 2);
            Render(device, texture, null, pass =>
            {
                pass.SetPipeline(pipeline);
                pass.SetVertexBuffer(0, vertexBuffer);
                pass.SetIndexBuffer(indexBuffer, RenderIndexFormat.Uint16);
                pass.SetBindGroup(0, rig.TintGroup, [0]);
                pass.DrawIndexed(6);
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, texture);
        }
        await RenderTest.Settle(context, demesne);
        // Linear 0.5 encodes to 187.5 or so, which rounds either way per driver.
        AssertPixel(pixels, 2, 1, 1, 188, 188, 188, tolerance: 1);
    }
}
