using System;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>How materials' shaders filter a texture and address outside it. Released by Dispose, or once collected (Renderer).</summary>
public sealed class Sampler : IDisposable
{
    private readonly Renderer renderer;

    // Null without a GPU (Renderer.WithoutGpu).
    internal RenderSampler? GpuSampler { get; }
    internal bool Released { get; private set; }

    internal Sampler(Renderer renderer, RenderFilterMode magnify, RenderFilterMode minify, RenderMipmapFilterMode mip, RenderAddressMode address)
    {
        this.renderer = renderer;
        if (!renderer.CanDraw)
        {
            return;
        }
        GpuSampler = renderer.Device.CreateSampler(new RenderSamplerDescriptor { MagFilter = magnify, MinFilter = minify, MipmapFilter = mip, AddressModeU = address, AddressModeV = address });
    }

    /// <summary>Hands the sampler's GPU object to its renderer for release.</summary>
    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    ~Sampler()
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
        renderer.QueueRelease(GpuSampler);
    }
}
