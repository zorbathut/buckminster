using System;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>How materials' shaders filter a texture and address outside it. Released by Dispose, or once collected (Renderer).</summary>
public sealed class Sampler : IDisposable
{
    private readonly Renderer renderer;

    internal RenderSampler GpuSampler { get; }
    internal bool Released { get; private set; }

    internal Sampler(Renderer renderer, RenderFilterMode filter, RenderAddressMode address)
    {
        this.renderer = renderer;
        GpuSampler = renderer.Device.CreateSampler(new RenderSamplerDescriptor { MagFilter = filter, MinFilter = filter, AddressModeU = address, AddressModeV = address });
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
