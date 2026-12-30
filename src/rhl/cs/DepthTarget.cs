using System;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>A depth texture a pass tests and writes depth against, cleared to the far plane (1) at the pass's start. Released by Dispose, or once collected (Renderer).</summary>
public sealed class DepthTarget : IDisposable
{
    // The one depth format: a pipeline's depth state must name its pass's depth format, and one format keeps that a constant.
    internal const RenderTextureFormat Format = RenderTextureFormat.Depth32Float;
    // Format's, which TexelBytes() gives for color formats only.
    private const ulong TexelBytes = 4;

    // Null without a GPU (Renderer.WithoutGpu).
    internal RenderTextureView? View { get; }

    private readonly LoadedHandle loaded;

    internal bool Released
    {
        get
        {
            return loaded.Released;
        }
    }

    /// <summary>The target's width in texels.</summary>
    public uint Width { get; }

    /// <summary>The target's height in texels.</summary>
    public uint Height { get; }

    private DepthTarget(LoadedHandle loaded, RenderTextureView? view, uint width, uint height)
    {
        this.loaded = loaded;
        View = view;
        Width = width;
        Height = height;
    }

    internal static DepthTarget Create(Renderer renderer, uint width, uint height, LoadedSite site)
    {
        ulong bytes = (ulong)width * height * TexelBytes;
        if (!renderer.CanDraw)
        {
            return new DepthTarget(renderer.Entries.Own(typeof(DepthTarget), site, bytes), null, width, height);
        }
        RenderTexture texture = renderer.Device.CreateTexture(new RenderTextureDescriptor { Width = width, Height = height, Format = Format, Usage = RenderTextureUsage.RenderAttachment });
        RenderTextureView view = Texture.ViewOf(texture);
        return new DepthTarget(renderer.Entries.Own(typeof(DepthTarget), site, bytes, view, texture), view, width, height);
    }

    /// <summary>Hands the target's GPU objects to its renderer for release.</summary>
    public void Dispose()
    {
        loaded.Dispose();
    }
}
