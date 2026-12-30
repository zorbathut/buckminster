using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Buckminster.Rhl;
using Buckminster.Rll;
using NUnit.Framework;

namespace Buckminster.Tests;

// A renderer with no GPU: what a headless run or a test loads its content through, from any thread and with no engine.
[TestFixture]
public class RendererWithoutGpuTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Vertex
    {
        public Vector2 Position;
        public Vector2 Uv;
    }

    private static readonly VertexLayout Layout = new VertexLayout(16, [new VertexElement("POSITION", 0, RenderVertexFormat.Float32x2, 0), new VertexElement("TEXCOORD", 0, RenderVertexFormat.Float32x2, 8)]);

    private static void MakeOneOfEach(Renderer renderer)
    {
        using Texture texture = renderer.CreateTexture<byte>(2, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[8], TextureContents.ColorPremultiplied);
        Assert.That((texture.Width, texture.Height, texture.Format, texture.Contents), Is.EqualTo((2u, 1u, RenderTextureFormat.Rgba8UnormSrgb, TextureContents.ColorPremultiplied)));
        texture.Write<byte>(new Rect2U(new Vector2U(1, 0), new Vector2U(2, 1)), new byte[4]);
        using Texture data = renderer.CreateTexture(new Image<Rgba8>(3, 2, new Rgba8[6]), TextureContents.Data);
        Assert.That(data.Format, Is.EqualTo(RenderTextureFormat.Rgba8Unorm));
        using Texture levels = renderer.CreateTexture([new Image<Rgba8>(4, 2), new Image<Rgba8>(2, 1), new Image<Rgba8>(1, 1)], TextureContents.ColorPremultiplied);
        Assert.That((levels.Width, levels.Height, levels.MipLevelCount), Is.EqualTo((4u, 2u, 3u)));
        using Sampler sampler = renderer.CreateSampler(RenderFilterMode.Linear, RenderAddressMode.ClampToEdge);
        using Sampler sharp = renderer.CreateSampler(RenderFilterMode.Nearest, RenderFilterMode.Linear, RenderMipmapFilterMode.Linear, RenderAddressMode.Repeat);
        using ShaderSetQuad.Material material = new ShaderSetQuad.Material(renderer);
        material.SetImage(texture);
        material.SetImageSampler(sampler);
        material.SetTint(Vector4.One);
        using Mesh small = renderer.CreateMesh<Vertex>(new Vertex[3], Layout, new ushort[] { 0, 1, 2 });
        using Mesh large = renderer.CreateMesh<Vertex>(new Vertex[3], Layout, new uint[] { 0, 1, 2 });
        using DepthTarget depth = renderer.CreateDepthTarget(4, 5);
        Assert.That((depth.Width, depth.Height), Is.EqualTo((4u, 5u)));
    }

    [Test]
    public void EveryKindOfResource_IsMade()
    {
        using Renderer renderer = Renderer.WithoutGpu();
        Assert.That(renderer.CanDraw, Is.False);
        MakeOneOfEach(renderer);
        Assert.That(ShaderSetQuad.Load(renderer), Is.SameAs(ShaderSetQuad.Load(renderer)));
        renderer.Pump();
    }

#pragma warning disable CA1416 // The analyzer knows only single-threaded browser-wasm, where blocking throws; [RequiresMultithreading] keeps the test off it.
    [Test]
    [RequiresMultithreading]
    public void OneRenderer_ServesManyThreadsAtOnce()
    {
        if (OperatingSystem.IsBrowser())
        {
            // WAITING.md ".NET's threaded wasm runtime: finalizable objects made while another thread allocates corrupt the heap".
            Assert.Ignore("the RHL's objects have finalizers, and .NET's threaded wasm runtime corrupts its heap when such an object is made while another thread allocates");
        }
        const int threads = 8;
        const int perThread = 200;
        using Renderer renderer = Renderer.WithoutGpu();
        ShaderSet[] sets = new ShaderSet[threads];
        Exception?[] failures = new Exception?[threads];
        using Barrier together = new Barrier(threads);
        Thread[] running = Enumerable.Range(0, threads).Select(index => new Thread(() =>
        {
            try
            {
                together.SignalAndWait();
                sets[index] = ShaderSetQuad.Load(renderer);
                for (int i = 0; i < perThread; ++i)
                {
                    MakeOneOfEach(renderer);
                }
            }
            catch (Exception exception)
            {
                failures[index] = exception;
            }
        })).ToArray();
        foreach (Thread thread in running)
        {
            thread.Start();
        }
        foreach (Thread thread in running)
        {
            thread.Join();
        }
        Assert.That(failures, Is.All.Null);
        Assert.That(sets, Is.All.SameAs(sets[0]), "a set asked for by many threads is still loaded once");
    }
#pragma warning restore CA1416

    [Test]
    public void APass_IsRefused()
    {
        using Renderer renderer = Renderer.WithoutGpu();
        // No encoder or target exists without a device to make them, so the refusal can't look at either.
        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => renderer.BeginPass(null!, null!, RenderTextureFormat.Rgba8UnormSrgb, null, null, ModeRequest.None))!;
        Assert.That(refused.Message, Does.Contain(nameof(Renderer.CanDraw)));
    }

    [Test]
    public void Disposed_ItRefusesUse()
    {
        Renderer renderer = Renderer.WithoutGpu();
        ShaderSet set = ShaderSetQuad.Load(renderer);
        Texture texture = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.R8Unorm, new byte[1], TextureContents.Data);
        renderer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => renderer.CreateSampler(RenderFilterMode.Linear, RenderAddressMode.Repeat));
        Assert.Throws<ObjectDisposedException>(() => set.CreateMaterial());
        texture.Dispose();
        Assert.That(texture.IsDisposed, Is.True);
    }

    private static void WithMaterial(Renderer renderer, Action<Material> use)
    {
        using Material material = ShaderSetQuad.Load(renderer).CreateMaterial();
        use(material);
    }

    // Arguments a load can get wrong, each refused alike with a GPU and without, so a headless run finds what a windowed one would.
    private static readonly (string What, Action<Renderer> Use)[] Refused =
    [
        ("an empty texture", renderer => renderer.CreateTexture<byte>(0, 1, RenderTextureFormat.Rgba8Unorm, [], TextureContents.Data)),
        ("too few texels", renderer => renderer.CreateTexture<byte>(2, 2, RenderTextureFormat.Rgba8Unorm, new byte[12], TextureContents.Data)),
        ("texels of a wider format", renderer => renderer.CreateTexture<byte>(2, 2, RenderTextureFormat.Rgba8Unorm, new byte[32], TextureContents.Data)),
        ("texels of a compressed format", renderer => renderer.CreateTexture<byte>(4, 4, RenderTextureFormat.Bc1RgbaUnorm, new byte[8], TextureContents.Data)),
        ("contents that aren't one", renderer => renderer.CreateTexture(new Image<Rgba8>(1, 1, new Rgba8[1]), (TextureContents)99)),
        ("levels that don't halve", renderer => renderer.CreateTexture([new Image<Rgba8>(4, 4), new Image<Rgba8>(3, 2)], TextureContents.Data)),
        ("no levels", renderer => renderer.CreateTexture([], TextureContents.Data)),
        ("a mip filter that isn't one", renderer => renderer.CreateSampler(RenderFilterMode.Linear, RenderFilterMode.Linear, (RenderMipmapFilterMode)99, RenderAddressMode.Repeat)),
        ("a filter that isn't one", renderer => renderer.CreateSampler((RenderFilterMode)99, RenderAddressMode.Repeat)),
        ("an address mode that isn't one", renderer => renderer.CreateSampler(RenderFilterMode.Linear, (RenderAddressMode)99)),
        ("an empty depth target", renderer => renderer.CreateDepthTarget(3, 0)),
        ("a mesh with no indices", renderer => renderer.CreateMesh<Vertex>(new Vertex[3], Layout, new ushort[0])),
        ("vertices of another stride", renderer => renderer.CreateMesh<float>(new float[3], Layout, new ushort[] { 0, 1, 2 })),
        ("a document that isn't one", renderer => renderer.LoadShaderSet("{}")),
        ("a parameter the set lacks", renderer => WithMaterial(renderer, material => material.Set("Nothing", 1f))),
        ("a parameter of another size", renderer => WithMaterial(renderer, material => material.Set("Tint", 1f))),
        ("a texture the set lacks", renderer => WithMaterial(renderer, material => material.SetTexture("Nothing", null!))),
    ];

    [Test]
    [RequiresGpu]
    public async Task WhatARendererRefuses_ItRefusesWithoutAGpuToo()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        using (Renderer real = new Renderer(context))
        {
            using Renderer without = Renderer.WithoutGpu();
            Assert.That(real.CanDraw, Is.True);
            foreach ((string what, Action<Renderer> use) in Refused)
            {
                Exception? onGpu = Assert.Catch(() => use(real), what);
                Exception? onNone = Assert.Catch(() => use(without), what);
                Assert.That((onNone!.GetType(), onNone.Message), Is.EqualTo((onGpu!.GetType(), onGpu.Message)), what);
            }
            // What a refusal leaves half made is finalized, where a throw would end the process.
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        await RenderTest.Settle(context, demesne);
    }

#pragma warning disable CA1416 // The analyzer knows only single-threaded browser-wasm, where blocking throws; [RequiresMultithreading] keeps this test off it.
    // Another thread disposes the renderer while this one is still loading through it: each creation either works or is refused, and nothing it made stays alive. The loading, which catches the refusal, is on the test's own thread (WAITING.md, dotnet/runtime#138322).
    [Test]
    [RequiresMultithreading]
    public void DisposedWhileAnotherThreadLoads_LeavesNothingAlive()
    {
        if (OperatingSystem.IsBrowser())
        {
            // WAITING.md ".NET's threaded wasm runtime: finalizable objects made while another thread allocates corrupt the heap".
            Assert.Ignore("the RHL's objects have finalizers, and .NET's threaded wasm runtime corrupts its heap when such an object is made while another thread allocates");
        }
        for (int round = 0; round < 20; ++round)
        {
            Renderer renderer = Renderer.WithoutGpu();
            List<Texture> made = new List<Texture>();
            using ManualResetEventSlim loading = new ManualResetEventSlim();
            Thread disposing = new Thread(() =>
            {
                loading.Wait();
                renderer.Dispose();
            });
            disposing.Start();
            Assert.Throws<ObjectDisposedException>(() =>
            {
                while (true)
                {
                    made.Add(renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.R8Unorm, new byte[1], TextureContents.Data));
                    loading.Set();
                }
            });
            disposing.Join();
            Assert.That(made, Is.Not.Empty);
            Assert.That(made.Where(texture => !texture.IsDisposed), Is.Empty);
        }
    }
#pragma warning restore CA1416
}
