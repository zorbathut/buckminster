using System;
using System.Runtime.CompilerServices;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>A texture materials sample. Released by Dispose, or once collected (Renderer).</summary>
public sealed class Texture : IDisposable
{
    private readonly Renderer renderer;

    internal RenderTexture GpuTexture { get; }
    internal RenderTextureView View { get; }
    internal bool Released { get; private set; }

    /// <summary>Whether the texture was disposed (or its renderer released it), so nothing can draw it any more.</summary>
    public bool IsDisposed
    {
        get
        {
            return Released;
        }
    }

    /// <summary>The texture's width in texels.</summary>
    public uint Width { get; }

    /// <summary>The texture's height in texels.</summary>
    public uint Height { get; }

    /// <summary>The texture's texel format.</summary>
    public RenderTextureFormat Format { get; }

    private Texture(Renderer renderer, RenderTexture texture)
    {
        this.renderer = renderer;
        GpuTexture = texture;
        View = texture.CreateView();
        Width = texture.Width;
        Height = texture.Height;
        Format = texture.Format;
    }

    internal static Texture CreateSampled<T>(Renderer renderer, uint width, uint height, RenderTextureFormat format, ReadOnlySpan<T> texels) where T : unmanaged
    {
        ulong bytes = (ulong)texels.Length * (ulong)Unsafe.SizeOf<T>();
        if (width == 0 || height == 0)
        {
            throw new ArgumentException($"a texture can't be {width}x{height}");
        }
        if (bytes % height != 0 || bytes / height % width != 0)
        {
            throw new ArgumentException($"{bytes} bytes of texels don't divide into {height} rows of {width} texels", nameof(texels));
        }
        RenderTexture texture = renderer.Device.CreateTexture(new RenderTextureDescriptor { Width = width, Height = height, Format = format, Usage = RenderTextureUsage.TextureBinding | RenderTextureUsage.CopyDst });
        renderer.Device.Queue.WriteTexture(new RenderTexelCopyTextureInfo { Texture = texture, MipLevel = 0, Origin = new RenderOrigin3D() }, texels, new RenderTexelCopyBufferLayout { BytesPerRow = (uint)(bytes / height), RowsPerImage = height }, new RenderExtent3D { Width = width, Height = height, DepthOrArrayLayers = 1 });
        return new Texture(renderer, texture);
    }

    /// <summary>Hands the texture's GPU objects to its renderer for release.</summary>
    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    ~Texture()
    {
        Release();
    }

    private void Release()
    {
        if (Released)
        {
            return;
        }
        Released = true;
        renderer.QueueRelease(View);
        renderer.QueueRelease(GpuTexture);
    }
}
