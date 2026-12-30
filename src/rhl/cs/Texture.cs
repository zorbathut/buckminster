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

    /// <summary>What the texels hold, as declared when it was created.</summary>
    public TextureContents Contents { get; }

    private Texture(Renderer renderer, RenderTexture texture, TextureContents contents)
    {
        Contents = contents;
        this.renderer = renderer;
        GpuTexture = texture;
        View = texture.CreateView();
        Width = texture.Width;
        Height = texture.Height;
        Format = texture.Format;
    }

    internal static Texture CreateSampled<T>(Renderer renderer, uint width, uint height, RenderTextureFormat format, ReadOnlySpan<T> texels, TextureContents contents) where T : unmanaged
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
        Texture texture = new Texture(renderer, renderer.Device.CreateTexture(new RenderTextureDescriptor { Width = width, Height = height, Format = format, Usage = RenderTextureUsage.TextureBinding | RenderTextureUsage.CopyDst }), contents);
        try
        {
            renderer.Device.Queue.WriteTexture(new RenderTexelCopyTextureInfo { Texture = texture.GpuTexture, MipLevel = 0, Origin = new RenderOrigin3D() }, texels, new RenderTexelCopyBufferLayout { BytesPerRow = (uint)(bytes / height), RowsPerImage = height }, new RenderExtent3D { Width = width, Height = height, DepthOrArrayLayers = 1 });
        }
        catch
        {
            // The write refuses what doesn't fit the format, and the caller never gets the texture to dispose.
            texture.Dispose();
            throw;
        }
        return texture;
    }

    /// <summary>Replaces the texels in <paramref name="region"/> with <paramref name="texels"/>, tightly packed rows of the format's texels. The write is queued: it lands before the next submit, so a draw already recorded but not yet submitted that samples this region sees the new texels.</summary>
    public void Write<T>(Rect2U region, ReadOnlySpan<T> texels) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(Released, this);
        if (region.Max.X > Width || region.Max.Y > Height || region.Max.X <= region.Min.X || region.Max.Y <= region.Min.Y)
        {
            throw new ArgumentOutOfRangeException(nameof(region), region, $"a write region must be non-empty and inside the {Width}x{Height} texture");
        }
        Vector2U size = region.Size;
        ulong bytes = (ulong)texels.Length * (ulong)Unsafe.SizeOf<T>();
        if (bytes % size.Y != 0 || bytes / size.Y % size.X != 0)
        {
            throw new ArgumentException($"{bytes} bytes of texels don't divide into {size.Y} rows of {size.X} texels", nameof(texels));
        }
        renderer.Device.Queue.WriteTexture(new RenderTexelCopyTextureInfo { Texture = GpuTexture, MipLevel = 0, Origin = new RenderOrigin3D { X = region.Min.X, Y = region.Min.Y } }, texels, new RenderTexelCopyBufferLayout { BytesPerRow = (uint)(bytes / size.Y), RowsPerImage = size.Y }, new RenderExtent3D { Width = size.X, Height = size.Y, DepthOrArrayLayers = 1 });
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

/// <summary>What a texture's texels hold. The engine keeps colour premultiplied (ARCHITECTURE "Color"), so colour textures are <see cref="ColorPremultiplied"/> unless a shader set that blends straight alpha is fed them; consumers that need one kind (the UI's images) refuse the others. The declaration never converts anything: <see cref="Texels"/> converts straight texels before upload.</summary>
public enum TextureContents
{
    /// <summary>Colour with alpha premultiplied into it: the engine's default.</summary>
    ColorPremultiplied,
    /// <summary>Colour with straight alpha, for shader sets that blend straight.</summary>
    ColorStraight,
    /// <summary>Not colour: masks, coverage, normals, lookups.</summary>
    Data,
}
