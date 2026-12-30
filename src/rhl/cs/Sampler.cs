using System;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>How materials' shaders filter a texture and address outside it. Released by Dispose, or once collected (Renderer).</summary>
public sealed class Sampler : IDisposable
{
    // Null without a GPU (Renderer.WithoutGpu).
    internal RenderSampler? GpuSampler { get; }
    private readonly LoadedHandle loaded;

    internal bool Released
    {
        get
        {
            return loaded.Released;
        }
    }

    private Sampler(LoadedHandle loaded, RenderSampler? gpuSampler)
    {
        this.loaded = loaded;
        GpuSampler = gpuSampler;
    }

    internal static Sampler Create(Renderer renderer, RenderFilterMode magnify, RenderFilterMode minify, RenderMipmapFilterMode mip, RenderAddressMode address, LoadedSite site)
    {
        RenderSampler? sampler = renderer.CanDraw ? renderer.Device.CreateSampler(new RenderSamplerDescriptor { MagFilter = magnify, MinFilter = minify, MipmapFilter = mip, AddressModeU = address, AddressModeV = address }) : null;
        return new Sampler(renderer.Entries.Own(typeof(Sampler), site, 0, sampler), sampler);
    }

    /// <summary>Hands the sampler's GPU object to its renderer for release.</summary>
    public void Dispose()
    {
        loaded.Dispose();
    }
}
