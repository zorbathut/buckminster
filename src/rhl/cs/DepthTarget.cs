using System;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>A depth texture a pass tests and writes depth against, cleared to the far plane (1) at the pass's start. Released by Dispose, or once collected (Renderer).</summary>
public sealed class DepthTarget : IDisposable
{
    // The one depth format: a pipeline's depth state must name its pass's depth format, and one format keeps that a constant.
    internal const RenderTextureFormat Format = RenderTextureFormat.Depth32Float;

    private readonly Renderer renderer;
    // Both null without a GPU (Renderer.WithoutGpu).
    private readonly RenderTexture? texture;
    internal RenderTextureView? View { get; }

    internal bool Released { get; private set; }

    /// <summary>The target's width in texels.</summary>
    public uint Width { get; }

    /// <summary>The target's height in texels.</summary>
    public uint Height { get; }

    internal DepthTarget(Renderer renderer, uint width, uint height)
    {
        this.renderer = renderer;
        Width = width;
        Height = height;
        if (!renderer.CanDraw)
        {
            return;
        }
        texture = renderer.Device.CreateTexture(new RenderTextureDescriptor { Width = width, Height = height, Format = Format, Usage = RenderTextureUsage.RenderAttachment });
        View = texture.CreateView();
    }

    /// <summary>Hands the target's GPU objects to its renderer for release.</summary>
    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    ~DepthTarget()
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
        renderer.QueueRelease(texture);
    }
}
