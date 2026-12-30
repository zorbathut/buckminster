using System;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Rll;
using NUnit.Framework;

namespace Buckminster.Tests;

// The public render API end to end, headless: resources from descriptors, a pass recorded and submitted, and the result read back against committed goldens.
[TestFixture]
[RequiresGpu]
public class RenderResourceTests
{
    // sRGB-encoding, as a window's surface is: the passes write linear color, and the stored bytes are what a display (and a PNG viewer) expects.
    private static RenderTexture Target(RenderDevice device, uint width, uint height)
    {
        return device.CreateTexture(new RenderTextureDescriptor { Width = width, Height = height, Format = RenderTextureFormat.Rgba8UnormSrgb, Usage = RenderTextureUsage.RenderAttachment | RenderTextureUsage.CopySrc });
    }

    // Records one pass into the target, clearing it, with `draw` recording into the pass, and submits it.
    private static void Render(RenderDevice device, RenderTexture target, Color clear, Action<RenderPassEncoder> draw)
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
    public async Task ClearMatchesTheCommittedGolden()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        // 6 wide keeps bytesPerRow off the 256-aligned stride, covering the readback repack.
        RenderTexture texture = Target(device, 6, 4);
        Render(device, texture, Color.Linear(0.0f, 1.0f, 0.5f, 1.0f), pass => { });
        byte[] pixels = await RenderTest.ReadRgba8(context, demesne, texture);
        texture.Destroy();
        await RenderTest.Settle(context, demesne);
        // Linear 0.5 encodes to 187.5 or so, which legitimately rounds either way per driver; 0 and 1 convert exactly.
        Golden.Check("clear-color", pixels, 6, 4, tolerance: 1);
    }

    // An integer target clears through its integer clear value, through the C# arena and back: 2^24 + 1 is the first unsigned integer f32 can't hold, so it pins that no float path is involved.
    [Test]
    public async Task IntegerClear_RoundTripsExactly_AndAColorClearOnItIsRefused()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        RenderTexture texture = device.CreateTexture(new RenderTextureDescriptor { Width = 2, Height = 2, Format = RenderTextureFormat.R32Uint, Usage = RenderTextureUsage.RenderAttachment | RenderTextureUsage.CopySrc });
        RenderTextureView view = texture.CreateView();
        RenderCommandEncoder refusedEncoder = device.CreateCommandEncoder();
        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => refusedEncoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = view, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = Color.Black }],
        }))!;
        Assert.That(refused.Message, Does.Contain("color_attachments[0]").And.Contain("clear_value_uint"));
        refusedEncoder.Destroy();
        RenderCommandEncoder encoder = device.CreateCommandEncoder();
        RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = view, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValueUint = new Vector4U(16_777_217, 0, 0, 0) }],
        });
        pass.End();
        device.Queue.Submit([encoder.Finish()]);
        view.Destroy();
        byte[] texels = await RenderTest.ReadRgba8(context, demesne, texture);
        texture.Destroy();
        await RenderTest.Settle(context, demesne);
        for (int at = 0; at < texels.Length; at += 4)
        {
            Assert.That(BitConverter.ToUInt32(texels, at), Is.EqualTo(16_777_217u));
        }
    }

    [Test]
    public async Task TriangleMatchesTheCommittedGolden()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        // Position (x, y) then color (r, g, b) per vertex, counter-clockwise.
        float[] vertices =
        {
            0.0f, 0.8f, 1.0f, 0.0f, 0.0f,
            -0.8f, -0.8f, 0.0f, 1.0f, 0.0f,
            0.8f, -0.8f, 0.0f, 0.0f, 1.0f,
        };
        RenderBuffer buffer = device.CreateBuffer(new RenderBufferDescriptor { Size = (ulong)(vertices.Length * sizeof(float)), Usage = RenderBufferUsage.Vertex | RenderBufferUsage.CopyDst });
        device.Queue.WriteBuffer(buffer, 0, vertices);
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
            Fragment = new RenderFragmentState { Module = module, EntryPoint = ShaderTriangle.FsMain, Targets = [new RenderColorTargetState { Format = RenderTextureFormat.Rgba8UnormSrgb }] },
        });
        RenderTexture texture = Target(device, 32, 32);
        Render(device, texture, Color.Linear(0f, 0f, 0f, 1.0f), pass =>
        {
            pass.SetPipeline(pipeline);
            pass.SetVertexBuffer(0, buffer);
            pass.Draw(3);
        });
        byte[] pixels = await RenderTest.ReadRgba8(context, demesne, texture);
        texture.Destroy();
        pipeline.Destroy();
        module.Destroy();
        buffer.Destroy();
        await RenderTest.Settle(context, demesne);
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

    // The provider's validation error is reported naming the call that caused it (thrown from it natively, logged at a later pump on web), and the device keeps working.
    [Test]
    public async Task ProviderValidation_ReportsTheOffendingCall()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        await RenderTest.ExpectRejected(scope, context, demesne, "render_texture_create", () => Target(device, 0, 4).Destroy());
        Target(device, 4, 4).Destroy();
        await RenderTest.Settle(context, demesne);
    }

    [Test]
    public async Task Texture_MipLevelCount_IsAsAsked_AndTheProviderRejectsAnImpossibleOne()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        RenderTexture one = device.CreateTexture(new RenderTextureDescriptor { Width = 5, Height = 3, Format = RenderTextureFormat.Rgba8UnormSrgb, Usage = RenderTextureUsage.TextureBinding });
        Assert.That(one.MipLevelCount, Is.EqualTo(1));
        one.Destroy();
        RenderTexture three = device.CreateTexture(new RenderTextureDescriptor { Width = 5, Height = 3, MipLevelCount = 3, Format = RenderTextureFormat.Rgba8UnormSrgb, Usage = RenderTextureUsage.TextureBinding });
        Assert.That(three.MipLevelCount, Is.EqualTo(3));
        three.Destroy();
        foreach (uint impossible in new uint[] { 0, 4 })
        {
            await RenderTest.ExpectRejected(scope, context, demesne, "render_texture_create", () => device.CreateTexture(new RenderTextureDescriptor { Width = 5, Height = 3, MipLevelCount = impossible, Format = RenderTextureFormat.Rgba8UnormSrgb, Usage = RenderTextureUsage.TextureBinding }).Destroy());
        }
        await RenderTest.Settle(context, demesne);
    }

    // A consuming call the provider rejects has still consumed its input: finishing an encoder with a pass open fails, and the encoder is gone.
    [Test]
    public async Task Finish_RejectedByTheProvider_StillRetiresTheEncoder()
    {
        bool passEndRejected = false;
        using EngineScope scope = new EngineScope(observe: record =>
        {
            passEndRejected = passEndRejected || record.Message.StartsWith("uncaptured WebGPU error", StringComparison.Ordinal);
        });
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        RenderTexture texture = Target(device, 4, 4);
        RenderTextureView view = texture.CreateView();
        RenderCommandEncoder encoder = device.CreateCommandEncoder();
        RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = view, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = Color.Transparent }],
        });
        RenderCommandBuffer? finished = null;
        await RenderTest.ExpectRejected(scope, context, demesne, "render_command_buffer_finish", () => finished = encoder.Finish());
        if (finished != null)
        {
            // Web only, where the rejected Finish still hands back a (invalid) command buffer: submitting is the one way to retire it, and the provider rejects that too.
            await RenderTest.ExpectRejected(scope, context, demesne, "render_queue_submit", () => device.Queue.Submit([finished]));
        }
        Assert.That(Assert.Throws<InvalidOperationException>(() => encoder.Finish())!.Message, Does.Contain("consumed by Finish"));
        // The pass outlived its encoder; ending it now is the provider's error too, and ends it either way. On web pass recording is unscoped (PassScope), so the report is an uncaptured error, which Dawn delivers on some later turn.
        if (OperatingSystem.IsBrowser())
        {
            scope.Expect(LogLevel.Error, record => record.Message.StartsWith("uncaptured WebGPU error", StringComparison.Ordinal));
            pass.End();
        }
        else
        {
            Assert.Throws<EngineValidationException>(() => pass.End());
        }
        view.Destroy();
        texture.Destroy();
        await RenderTest.Settle(context, demesne);
        if (OperatingSystem.IsBrowser())
        {
            await RenderTest.PumpUntil(context, () => passEndRejected, "the rejected End's uncaptured error never arrived");
        }
    }

    // Destroy abandons a transient early, as webgpu.h's release does: a pass destroyed unended leaves its encoder unable to finish.
    [Test]
    public async Task Destroy_OfAnUnendedPass_LeavesItsEncoderUnableToFinish()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        RenderTexture texture = Target(device, 4, 4);
        RenderTextureView view = texture.CreateView();
        RenderCommandEncoder encoder = device.CreateCommandEncoder();
        RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = view, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = Color.Transparent }],
        });
        pass.Destroy();
        Assert.That(Assert.Throws<InvalidOperationException>(() => pass.End())!.Message, Does.Contain("destroyed"));
        RenderCommandBuffer? finished = null;
        await RenderTest.ExpectRejected(scope, context, demesne, "render_command_buffer_finish", () => finished = encoder.Finish());
        // Web only, where the rejected Finish still hands back an (invalid) command buffer: destroying it ends it unsubmitted.
        finished?.Destroy();
        view.Destroy();
        texture.Destroy();
        await RenderTest.Settle(context, demesne);
    }

    // Generated classes with a Destroy are IDisposable, Dispose being Destroy: a using block ends a transient on every path, and disposing one a call already consumed does nothing.
    [Test]
    public async Task Dispose_EndsATransientUnlessAlreadyConsumed()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        RenderCommandEncoder abandoned;
        using (RenderCommandEncoder encoder = device.CreateCommandEncoder())
        {
            abandoned = encoder;
        }
        Assert.That(Assert.Throws<InvalidOperationException>(() => abandoned.Finish())!.Message, Does.Contain("destroyed"));
        RenderCommandEncoder finishing = device.CreateCommandEncoder();
        using (RenderCommandBuffer commands = finishing.Finish())
        {
            finishing.Dispose();
            device.Queue.Submit([commands]);
        }
        await RenderTest.Settle(context, demesne);
    }

    [Test]
    public async Task FinishAndSubmit_RetireWhatTheyConsume()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderDevice device = context.Device;
        RenderCommandEncoder encoder = device.CreateCommandEncoder();
        RenderCommandBuffer commands = encoder.Finish();
        Assert.That(Assert.Throws<InvalidOperationException>(() => encoder.Finish())!.Message, Does.Contain("consumed by Finish"));
        device.Queue.Submit([commands]);
        Assert.That(Assert.Throws<InvalidOperationException>(() => device.Queue.Submit([commands]))!.Message, Does.Contain("consumed by Submit"));
        await RenderTest.Settle(context, demesne);
    }

    // What's left when a demesne goes is released with it, and reported as one warning naming each kind.
    [Test]
    public async Task DemesneDestroyed_WithATextureLeftAlive_WarnsOnce()
    {
        using EngineScope scope = new EngineScope();
        scope.Expect(LogLevel.Warn, record => record.Message.Contains("GPU objects still alive", StringComparison.Ordinal) && record.Message.Contains("1 rll::textures", StringComparison.Ordinal));
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        context.Device.CreateTexture(new RenderTextureDescriptor { Width = 4, Height = 4, Format = RenderTextureFormat.Rgba8Unorm, Usage = RenderTextureUsage.CopySrc });
        await RenderTest.Settle(context, demesne);
    }

    // With no engine to deliver a record, the report goes to stderr: a buffered one would surface in the next engine's log, or never. The second scope would fail on it.
    [Test]
    public async Task DemesneDestroyed_AfterTheEngine_LeavesNoRecordForTheNext()
    {
        Demesne demesne;
        using (EngineScope scope = new EngineScope())
        {
            demesne = new Demesne();
            RenderContext context = await RenderTest.ReadyContext(demesne);
            context.Device.CreateTexture(new RenderTextureDescriptor { Width = 4, Height = 4, Format = RenderTextureFormat.Rgba8Unorm, Usage = RenderTextureUsage.CopySrc });
            await RenderTest.Settle(context, demesne);
        }
        demesne.Dispose();
        using EngineScope next = new EngineScope();
    }
}
