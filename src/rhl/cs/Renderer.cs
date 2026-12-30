using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>The RHL for one render context: it creates shader sets, materials, meshes, textures and samplers, and begins passes. It owns what those share (pipelines, layouts) and releases what they leave behind: an RHL object disposed, or collected without being disposed, hands its GPU objects to its renderer, which releases them when no pass is open (at BeginPass and Pump). So RHL objects need no Dispose to be released, only to be released promptly. Disposing the renderer releases everything it owns and everything queued, and refuses any later use; RHL objects must not outlive it. A renderer belongs to its context's thread, except one <see cref="WithoutGpu"/>, which any number of threads may share.</summary>
public sealed class Renderer : IDisposable
{
    // WebGPU's minimum uniform buffer offset alignment, which every adapter supports: per-draw parameters sit at multiples of it in a pass's uniform buffer.
    internal const uint UniformAlignment = 256;

    private readonly ConcurrentQueue<IDisposable> releases = new ConcurrentQueue<IDisposable>();
    // Null without a GPU.
    private readonly RenderDevice? device;
    // Guards shaderSets, for a renderer that several threads share.
    private readonly object shaderSetsLock = new object();
    // By document text: loading a set's document again returns the set already loaded.
    private readonly Dictionary<string, ShaderSet> shaderSets = new Dictionary<string, ShaderSet>(StringComparer.Ordinal);
    private bool passOpen;
    private volatile bool disposed;

    internal RenderDevice Device
    {
        get { return device ?? throw new InvalidOperationException($"this renderer has no GPU (Renderer.WithoutGpu; {nameof(CanDraw)} says so)"); }
    }

    /// <summary>Whether the renderer has a GPU to draw with. Without one (<see cref="WithoutGpu"/>) it makes resources and refuses passes.</summary>
    public bool CanDraw
    {
        get { return device != null; }
    }

    /// <summary>A renderer for a context whose initialization is Ready.</summary>
    public Renderer(RenderContext context)
    {
        if (context.Status != RenderInitStatus.Ready)
        {
            throw new InvalidOperationException($"a renderer needs a Ready render context; this one is {context.Status}");
        }
        device = context.Device;
    }

    private Renderer()
    {
    }

    /// <summary>A renderer with no GPU, for a run or a test that loads what it would draw and never draws it. It makes every kind of resource with the checks a renderer with a GPU makes itself, keeps none of the data, and refuses passes; what only a GPU's driver checks (whether a shader compiles, the largest texture) goes unchecked. It needs no engine, and any number of threads may share it, each using its own materials. Not yet in a threaded web build, though, where .NET corrupts its heap when a thread makes objects with finalizers, as these are, while another allocates anything (dotnet/runtime#137903).</summary>
    public static Renderer WithoutGpu()
    {
        return new Renderer();
    }

    /// <summary>The shader set a document (a ShaderSet class's Document constant) describes, compiled the first time it's asked for and the same set after that. Sets live as long as the renderer.</summary>
    public ShaderSet LoadShaderSet(string document)
    {
        CheckUsable();
        lock (shaderSetsLock)
        {
            if (!shaderSets.TryGetValue(document, out ShaderSet? set))
            {
                set = new ShaderSet(this, ShaderSetDocument.Parse(document));
                shaderSets[document] = set;
            }
            return set;
        }
    }

    /// <summary>A texture shaders can sample, with one mip level holding `texels`: tightly packed rows of the format's texels, width by height. `contents` declares what they hold, which consumers may check (colour is premultiplied by convention; <see cref="Texels"/> converts straight colour before upload).</summary>
    public Texture CreateTexture<T>(uint width, uint height, RenderTextureFormat format, ReadOnlySpan<T> texels, TextureContents contents) where T : unmanaged
    {
        CheckUsable();
        return Texture.CreateSampled(this, width, height, format, texels, contents);
    }

    /// <summary>A texture shaders can sample, with one mip level holding <paramref name="image"/>'s pixels unchanged. <paramref name="contents"/> declares what they hold, as for the other overload, and picks the format: colour, premultiplied or straight, is sRGB-encoded (<see cref="RenderTextureFormat.Rgba8UnormSrgb"/>), and <see cref="TextureContents.Data"/> is read unconverted (<see cref="RenderTextureFormat.Rgba8Unorm"/>). Nothing is converted: a decoded file's straight colour is premultiplied first (<see cref="Texels.PremultiplyRgba8Srgb(Span{Rgba8})"/>) to be created as <see cref="TextureContents.ColorPremultiplied"/>.</summary>
    public Texture CreateTexture(Image<Rgba8> image, TextureContents contents)
    {
        return CreateTexture([image], contents);
    }

    /// <summary>A texture with mip levels, the smaller versions of itself that a sampler reads where the texture is drawn small: <paramref name="levels"/>[0] is its full size, and each level after it is half the one before, rounded down but at least 1 (100x60, 50x30, 25x15, 12x7). They may stop before 1x1; drawn smaller still, the texture keeps showing the last. An atlas stops before its images blend into each other. <paramref name="contents"/> is every level's, and picks the format as for one image. The levels are taken as they are, so whoever makes them averages colour in linear (<see cref="Color.LinearFromSrgb"/>), not its encoded bytes, which would come out too dark, and after premultiplying where the texture is <see cref="TextureContents.ColorPremultiplied"/>.</summary>
    public Texture CreateTexture(ReadOnlySpan<Image<Rgba8>> levels, TextureContents contents)
    {
        CheckUsable();
        RenderTextureFormat format = contents switch
        {
            TextureContents.ColorPremultiplied or TextureContents.ColorStraight => RenderTextureFormat.Rgba8UnormSrgb,
            TextureContents.Data => RenderTextureFormat.Rgba8Unorm,
            _ => throw new ArgumentOutOfRangeException(nameof(contents), contents, "not a TextureContents value"),
        };
        return Texture.CreateSampled(this, levels, format, contents);
    }

    /// <summary>A depth target for passes to test and write depth against, cleared to the far plane (1) at each pass's start.</summary>
    public DepthTarget CreateDepthTarget(uint width, uint height)
    {
        CheckUsable();
        if (width == 0 || height == 0)
        {
            throw new ArgumentException($"a depth target can't be {width}x{height}");
        }
        return new DepthTarget(this, width, height);
    }

    /// <summary>A sampler: how shaders filter a texture and address outside it. <paramref name="filter"/> is used throughout, between mip levels too: Linear blends the two nearest levels, and Nearest takes the nearer.</summary>
    public Sampler CreateSampler(RenderFilterMode filter, RenderAddressMode address)
    {
        RenderMipmapFilterMode mip = filter switch
        {
            RenderFilterMode.Nearest => RenderMipmapFilterMode.Nearest,
            RenderFilterMode.Linear => RenderMipmapFilterMode.Linear,
            _ => throw new ArgumentOutOfRangeException(nameof(filter), filter, "not a RenderFilterMode value"),
        };
        return CreateSampler(filter, filter, mip, address);
    }

    /// <summary>A sampler with a filter for each case: <paramref name="magnify"/> where the texture is drawn larger than it is, <paramref name="minify"/> where it is drawn smaller, and <paramref name="mip"/> between its mip levels. Nearest, Linear and Linear are crisp close up and smooth far away.</summary>
    public Sampler CreateSampler(RenderFilterMode magnify, RenderFilterMode minify, RenderMipmapFilterMode mip, RenderAddressMode address)
    {
        CheckUsable();
        CheckDefined(magnify, nameof(magnify));
        CheckDefined(minify, nameof(minify));
        CheckDefined(mip, nameof(mip));
        CheckDefined(address, nameof(address));
        return new Sampler(this, magnify, minify, mip, address);
    }

    /// <summary>A mesh: vertices laid out by `layout`, whose stride must be T's size, drawn as triangles by 16-bit indices.</summary>
    public Mesh CreateMesh<T>(ReadOnlySpan<T> vertices, VertexLayout layout, ReadOnlySpan<ushort> indices) where T : unmanaged
    {
        CheckUsable();
        return Mesh.Create(this, vertices, layout, indices, RenderIndexFormat.Uint16);
    }

    /// <summary>A mesh: vertices laid out by `layout`, whose stride must be T's size, drawn as triangles by 32-bit indices.</summary>
    public Mesh CreateMesh<T>(ReadOnlySpan<T> vertices, VertexLayout layout, ReadOnlySpan<uint> indices) where T : unmanaged
    {
        CheckUsable();
        return Mesh.Create(this, vertices, layout, indices, RenderIndexFormat.Uint32);
    }

    /// <summary>Begins a pass drawing into `target`, a view in `format`, recorded into the caller's `encoder` when the pass's End is called: draws are recorded in the order they're made, and the caller then finishes and submits the encoder as it would for any RLL work. `clear` clears the target first, written as given (null loads what it holds); the engine's colour targets hold premultiplied colour, so a translucent clear should be premultiplied (<see cref="Color.Premultiply"/>); `depth` is cleared to 1 and tested against. `modes` picks each draw's shader from its material's set. One pass is open at a time.</summary>
    public Pass BeginPass(RenderCommandEncoder encoder, RenderTextureView target, RenderTextureFormat format, Color? clear, DepthTarget? depth, ModeRequest modes)
    {
        CheckUsable();
        if (!CanDraw)
        {
            throw new InvalidOperationException($"this renderer has no GPU to draw with ({nameof(CanDraw)} is false)");
        }
        if (passOpen)
        {
            throw new InvalidOperationException("a pass is already open on this renderer; end it first");
        }
        if (depth != null && depth.Released)
        {
            throw new ObjectDisposedException(nameof(DepthTarget), "the pass's depth target was disposed");
        }
        if (depth != null && depth.View == null)
        {
            throw new ArgumentException("the pass's depth target was made by a renderer with no GPU", nameof(depth));
        }
        DrainReleases();
        passOpen = true;
        return new Pass(this, encoder, target, format, clear, depth, modes);
    }

    /// <summary>Releases the GPU objects of RHL objects disposed or collected since the last release. Call it once a frame, outside any pass, so a frame that opens no pass still releases them.</summary>
    public void Pump()
    {
        CheckUsable();
        if (passOpen)
        {
            throw new InvalidOperationException("Pump runs between passes; end the open pass first");
        }
        DrainReleases();
    }

    /// <summary>Releases the shader sets with their pipelines and layouts, and everything queued for release. RHL objects still alive keep their GPU objects until the demesne tears down, which reports them as leaks.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        if (passOpen)
        {
            throw new InvalidOperationException("the renderer has a pass open; end or abandon it before disposing the renderer");
        }
        disposed = true;
        lock (shaderSetsLock)
        {
            foreach (ShaderSet set in shaderSets.Values)
            {
                set.Release();
            }
            shaderSets.Clear();
        }
        DrainReleases();
    }

    // Called from finalizers as well as Dispose, so it only enqueues: GPU objects are released on the thread driving the renderer. Null for what has no GPU side (WithoutGpu).
    internal void QueueRelease(IDisposable? gpuObject)
    {
        if (gpuObject != null)
        {
            releases.Enqueue(gpuObject);
        }
    }

    internal void PassEnded()
    {
        passOpen = false;
    }

    internal void CheckUsable()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(Renderer));
        }
    }

    internal int ReleasesQueued
    {
        get
        {
            return releases.Count;
        }
    }

    private static void CheckDefined<T>(T value, string parameter) where T : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(parameter, value, $"not a {typeof(T).Name} value");
        }
    }

    private void DrainReleases()
    {
        while (releases.TryDequeue(out IDisposable? gpuObject))
        {
            gpuObject.Dispose();
        }
    }
}
