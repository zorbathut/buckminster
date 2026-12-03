using System;
using System.Runtime.InteropServices;
using Buckminster;
using Buckminster.Rll.Ffi;
using NUnit.Framework;
using RllNative = Buckminster.Rll.Ffi.Native;

namespace Buckminster.Tests;

// The public render tier end to end, headless: resources from descriptors, a pass recorded and submitted, and the result read back against committed goldens.
[TestFixture]
public class RenderResourceTests
{
    private static RenderContext PumpToReady(Demesne demesne)
    {
        RenderContext context = new RenderContext(demesne);
        int pumps = 0;
        while (context.Status != RenderInitStatus.Ready)
        {
            context.Pump();
            Assert.That(context.Status, Is.Not.EqualTo(RenderInitStatus.Failed), "render init failed while preparing a test demesne");
            pumps += 1;
            Assert.That(pumps, Is.LessThan(1000), "render init never became ready");
        }
        return context;
    }

    private static RenderTexture Target(RenderDevice device, uint width, uint height)
    {
        return device.CreateTexture(new RenderTextureDescriptor { Width = width, Height = height, Format = RenderTextureFormat.Rgba8Unorm, Usage = RenderTextureUsage.RenderAttachment | RenderTextureUsage.CopySrc });
    }

    private static byte[] ReadBack(Demesne demesne, RenderTexture texture)
    {
        byte[] pixels = new byte[texture.Width * texture.Height * 4];
        RllNative.RenderTextureReadRgba8(demesne.Handle, texture.Handle, pixels);
        return pixels;
    }

    // Records one pass into the target, clearing it, with `draw` recording into the pass, and submits it.
    private static void Render(RenderDevice device, RenderTexture target, RenderColor clear, Action<RenderPassEncoder> draw)
    {
        RenderTextureView view = target.CreateView();
        RenderCommandEncoder encoder = device.CreateCommandEncoder();
        RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = view, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = clear }],
        });
        draw(pass);
        pass.End();
        device.Queue.Submit([encoder.Finish()]);
        view.Destroy();
    }

    [Test]
    public void ClearMatchesTheCommittedGolden()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderDevice device = PumpToReady(demesne).Device;
        // 6 wide keeps bytesPerRow off the 256-aligned stride, covering the readback repack.
        RenderTexture texture = Target(device, 6, 4);
        Render(device, texture, new RenderColor { R = 0.0, G = 1.0, B = 0.5, A = 1.0 }, pass => { });
        byte[] pixels = ReadBack(demesne, texture);
        texture.Destroy();
        // 0.5 (127.5) legitimately rounds either way per driver; 0 and 1 convert exactly.
        Golden.Check("clear-color", pixels, 6, 4, tolerance: 1);
    }

    [Test]
    public void TriangleMatchesTheCommittedGolden()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderDevice device = PumpToReady(demesne).Device;
        // Position (x, y) then color (r, g, b) per vertex, counter-clockwise.
        float[] vertices =
        {
            0.0f, 0.8f, 1.0f, 0.0f, 0.0f,
            -0.8f, -0.8f, 0.0f, 1.0f, 0.0f,
            0.8f, -0.8f, 0.0f, 0.0f, 1.0f,
        };
        RenderBuffer buffer = device.CreateBuffer(new RenderBufferDescriptor { Size = (ulong)(vertices.Length * sizeof(float)), Usage = RenderBufferUsage.Vertex | RenderBufferUsage.CopyDst });
        device.Queue.WriteBuffer(buffer, 0, MemoryMarshal.AsBytes<float>(vertices));
        RenderShaderModule module = device.CreateShaderModule(new RenderShaderModuleDescriptor { Code = ShaderTriangle.Wgsl });
        RenderPipeline pipeline = device.CreateRenderPipeline(new RenderPipelineDescriptor
        {
            Vertex = new RenderVertexState
            {
                Module = module,
                EntryPoint = ShaderTriangle.VsMain,
                Buffers =
                [
                    new RenderVertexBufferLayout
                    {
                        ArrayStride = 5 * sizeof(float),
                        Attributes =
                        [
                            new RenderVertexAttribute { Format = RenderVertexFormat.Float32x2, Offset = 0, ShaderLocation = 0 },
                            new RenderVertexAttribute { Format = RenderVertexFormat.Float32x3, Offset = 2 * sizeof(float), ShaderLocation = 1 },
                        ],
                    },
                ],
            },
            Fragment = new RenderFragmentState { Module = module, EntryPoint = ShaderTriangle.FsMain, Targets = [new RenderColorTargetState { Format = RenderTextureFormat.Rgba8Unorm }] },
        });
        RenderTexture texture = Target(device, 32, 32);
        Render(device, texture, new RenderColor { A = 1.0 }, pass =>
        {
            pass.SetPipeline(pipeline);
            pass.SetVertexBuffer(0, buffer);
            pass.Draw(3);
        });
        byte[] pixels = ReadBack(demesne, texture);
        texture.Destroy();
        pipeline.Destroy();
        module.Destroy();
        buffer.Destroy();
        // Interpolated colors may differ by a rounding step or two between rasterizers; coverage itself is fixed by the spec's rules.
        Golden.Check("triangle", pixels, 32, 32, tolerance: 2);
    }

    [Test]
    public void Device_BeforeReady_Throws()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = new RenderContext(demesne);
        Assert.Throws<InvalidOperationException>(() => _ = context.Device);
    }

    // The provider's validation error surfaces from the call that caused it, and the device keeps working.
    [Test]
    public void ProviderValidation_ThrowsFromTheOffendingCall()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderDevice device = PumpToReady(demesne).Device;
        EngineValidationException error = Assert.Throws<EngineValidationException>(() => Target(device, 0, 4))!;
        Assert.That(error.Message, Is.Not.Empty);
        Target(device, 4, 4).Destroy();
    }

    // A consuming call the provider rejects has still consumed its input: finishing an encoder with a pass open fails, and the encoder is gone.
    [Test]
    public void Finish_RejectedByTheProvider_StillRetiresTheEncoder()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderDevice device = PumpToReady(demesne).Device;
        RenderTexture texture = Target(device, 4, 4);
        RenderTextureView view = texture.CreateView();
        RenderCommandEncoder encoder = device.CreateCommandEncoder();
        RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = view, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store }],
        });
        Assert.Throws<EngineValidationException>(() => encoder.Finish());
        Assert.That(Assert.Throws<InvalidOperationException>(() => encoder.Finish())!.Message, Does.Contain("consumed by Finish"));
        // The pass outlived its encoder; ending it now is the provider's error too, and ends it either way.
        Assert.Throws<EngineValidationException>(() => pass.End());
        view.Destroy();
        texture.Destroy();
    }

    [Test]
    public void FinishAndSubmit_RetireWhatTheyConsume()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderDevice device = PumpToReady(demesne).Device;
        RenderCommandEncoder encoder = device.CreateCommandEncoder();
        RenderCommandBuffer commands = encoder.Finish();
        Assert.That(Assert.Throws<InvalidOperationException>(() => encoder.Finish())!.Message, Does.Contain("consumed by Finish"));
        device.Queue.Submit([commands]);
        Assert.That(Assert.Throws<InvalidOperationException>(() => device.Queue.Submit([commands]))!.Message, Does.Contain("consumed by Submit"));
    }
}
