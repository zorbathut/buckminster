using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>A texture materials sample. Released by Dispose, or once collected (Renderer).</summary>
public sealed class Texture : IDisposable
{
    private readonly Renderer renderer;

    // Both null without a GPU (Renderer.WithoutGpu).
    internal RenderTexture? GpuTexture { get; }
    internal RenderTextureView? View { get; }
    private readonly LoadedHandle loaded;

    internal bool Released
    {
        get
        {
            return loaded.Released;
        }
    }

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

    /// <summary>How many mip levels the texture has, the full-size one included.</summary>
    public uint MipLevelCount { get; }

    /// <summary>The texture's texel format.</summary>
    public RenderTextureFormat Format { get; }

    /// <summary>What the texels hold, as declared when it was created.</summary>
    public TextureContents Contents { get; }

    private Texture(Renderer renderer, LoadedHandle loaded, RenderTexture? texture, RenderTextureView? view, uint width, uint height, uint mipLevelCount, RenderTextureFormat format, TextureContents contents)
    {
        Contents = contents;
        this.renderer = renderer;
        GpuTexture = texture;
        View = view;
        this.loaded = loaded;
        Width = width;
        Height = height;
        MipLevelCount = mipLevelCount;
        Format = format;
    }

    internal static Texture CreateSampled<T>(Renderer renderer, uint width, uint height, RenderTextureFormat format, ReadOnlySpan<T> texels, TextureContents contents, LoadedSite site) where T : unmanaged
    {
        CheckSize(width, height);
        // Ahead of the device, which refuses some of these formats in its own words.
        TexelSize(format);
        return Create(renderer, width, height, 1, format, contents, site, texels, static (texture, texels) => texture.WriteLevel(0, new Rect2U(Vector2U.Zero, new Vector2U(texture.Width, texture.Height)), texels));
    }

    internal static Texture CreateSampled(Renderer renderer, ReadOnlySpan<Image<Rgba8>> levels, RenderTextureFormat format, TextureContents contents, LoadedSite site)
    {
        if (levels.IsEmpty)
        {
            throw new ArgumentException("a texture needs at least its full-size level, but no levels were given", nameof(levels));
        }
        uint width = levels[0].Width;
        uint height = levels[0].Height;
        CheckSize(width, height);
        int most = BitOperations.Log2(Math.Max(width, height)) + 1;
        if (levels.Length > most)
        {
            throw new ArgumentException($"a {width}x{height} texture has at most {most} mip levels, the last 1x1, but {levels.Length} were given", nameof(levels));
        }
        for (int level = 1; level < levels.Length; level++)
        {
            Vector2U size = LevelSize(width, height, level);
            if (levels[level].Width != size.X || levels[level].Height != size.Y)
            {
                throw new ArgumentException($"levels[{level}] is {levels[level].Width}x{levels[level].Height}, but level {level} of a {width}x{height} texture is {size.X}x{size.Y}: each level is half the one before, rounded down but at least 1", nameof(levels));
            }
        }
        return Create(renderer, width, height, (uint)levels.Length, format, contents, site, levels, static (texture, levels) =>
        {
            for (int level = 0; level < levels.Length; level++)
            {
                texture.WriteLevel<Rgba8>((uint)level, new Rect2U(Vector2U.Zero, LevelSize(texture.Width, texture.Height, level)), levels[level].Pixels);
            }
        });
    }

    // The texture's view, destroying the texture if it can't be made, since nothing owns it yet.
    internal static RenderTextureView ViewOf(RenderTexture texture)
    {
        try
        {
            return texture.CreateView();
        }
        catch (Exception)
        {
            texture.Destroy();
            throw;
        }
    }

    private static void CheckSize(uint width, uint height)
    {
        if (width == 0 || height == 0)
        {
            throw new ArgumentException($"a texture can't be {width}x{height}");
        }
    }

    // Bytes per texel, refusing a format that has none.
    private static uint TexelSize(RenderTextureFormat format)
    {
        return format.TexelBytes() ?? throw new ArgumentException($"{format} isn't an uncompressed color format, the only kind a texture is made from texels in", nameof(format));
    }

    private static Vector2U LevelSize(uint width, uint height, int level)
    {
        return new Vector2U(Math.Max(1, width >> level), Math.Max(1, height >> level));
    }

    // The texture, once `fill` has written `source` into it.
    private static Texture Create<TSource>(Renderer renderer, uint width, uint height, uint mipLevelCount, RenderTextureFormat format, TextureContents contents, LoadedSite site, TSource source, Action<Texture, TSource> fill) where TSource : allows ref struct
    {
        RenderTexture? gpuTexture = renderer.CanDraw ? renderer.Device.CreateTexture(new RenderTextureDescriptor { Width = width, Height = height, MipLevelCount = mipLevelCount, Format = format, Usage = RenderTextureUsage.TextureBinding | RenderTextureUsage.CopyDst }) : null;
        ulong bytes = 0;
        for (int level = 0; level < mipLevelCount; level++)
        {
            Vector2U size = LevelSize(width, height, level);
            bytes += (ulong)size.X * size.Y * TexelSize(format);
        }
        RenderTextureView? view = gpuTexture == null ? null : ViewOf(gpuTexture);
        Texture texture = new Texture(renderer, renderer.Entries.Own(typeof(Texture), site, bytes, view, gpuTexture), gpuTexture, view, width, height, mipLevelCount, format, contents);
        try
        {
            fill(texture, source);
        }
        catch
        {
            // A write refuses what doesn't fit the format, or fails for want of memory, and the caller never gets the texture to dispose.
            texture.Dispose();
            throw;
        }
        return texture;
    }

    /// <summary>Replaces the texels in <paramref name="region"/> with <paramref name="texels"/>, tightly packed rows of the format's texels. The write is queued: it lands before the next submit, so a draw already recorded but not yet submitted that samples this region sees the new texels. Refused on a texture with several mip levels, whose other levels would keep showing the old texels.</summary>
    public void Write<T>(Rect2U region, ReadOnlySpan<T> texels) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(Released, this);
        if (MipLevelCount > 1)
        {
            throw new InvalidOperationException($"this texture has {MipLevelCount} mip levels, and writing its full-size one would leave the others showing the old texels: create a new texture from new levels instead");
        }
        if (region.Max.X > Width || region.Max.Y > Height || region.Max.X <= region.Min.X || region.Max.Y <= region.Min.Y)
        {
            throw new ArgumentOutOfRangeException(nameof(region), region, $"a write region must be non-empty and inside the {Width}x{Height} texture");
        }
        WriteLevel(0, region, texels);
    }

    private void WriteLevel<T>(uint level, Rect2U region, ReadOnlySpan<T> texels) where T : unmanaged
    {
        Vector2U size = region.Size;
        // Checked here, not left to the RLL, so it is checked with no GPU too.
        ulong bytes = (ulong)texels.Length * (ulong)Unsafe.SizeOf<T>();
        ulong needed = (ulong)size.X * size.Y * TexelSize(Format);
        if (bytes != needed)
        {
            throw new ArgumentException($"{size.X}x{size.Y} texels of {Format} take {needed} bytes, but these are {bytes}", nameof(texels));
        }
        if (GpuTexture == null)
        {
            return;
        }
        renderer.Device.Queue.WriteTexture(new RenderTexelCopyTextureInfo { Texture = GpuTexture, MipLevel = level, Origin = new RenderOrigin3D { X = region.Min.X, Y = region.Min.Y } }, texels, new RenderTexelCopyBufferLayout { BytesPerRow = (uint)(bytes / size.Y), RowsPerImage = size.Y }, new RenderExtent3D { Width = size.X, Height = size.Y, DepthOrArrayLayers = 1 });
    }

    // Has `material`, one of `materialRenderer`'s, released with the texture.
    internal void Tie(Renderer materialRenderer, LoadedHandle material)
    {
        if (materialRenderer != renderer)
        {
            throw new ArgumentException("the texture is another renderer's");
        }
        renderer.Entries.Tie(material.Entry, loaded.Entry);
    }

    /// <summary>Hands the texture's GPU objects to its renderer for release.</summary>
    public void Dispose()
    {
        loaded.Dispose();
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
