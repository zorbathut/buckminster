using System;
using Buckminster.Rll.Ffi;

namespace Buckminster.Rll;

/// <summary>One frame of a surface: acquires the surface's texture with a view of it to render into, then presents the frame and releases both. The encoder, the passes and the Submit stay the caller's. Hold it in a using: Present ends a frame normally, and disposing one that was never presented releases it unpresented, abandoning it. That is an error, which the surface's next acquire reports and recovers from, but it keeps an exception thrown mid-frame from leaving the surface stuck with a frame out. Texture and View are valid only until Present or Dispose.</summary>
public sealed class RenderFrame : IDisposable
{
    private readonly RenderSurface surface;
    private bool presented;
    private bool released;

    /// <summary>The surface's texture for this frame.</summary>
    public RenderTexture Texture { get; }

    /// <summary>A view of the whole texture, in the surface's configured format: the color attachment to render the frame into.</summary>
    public RenderTextureView View { get; }

    /// <summary>The format View is in, the surface's configured format: what a pipeline drawing into the frame targets.</summary>
    public RenderTextureFormat Format
    {
        get
        {
            return Texture.Format;
        }
    }

    private RenderFrame(RenderSurface surface, RenderTexture texture, RenderTextureView view)
    {
        this.surface = surface;
        Texture = texture;
        View = view;
    }

    /// <summary>Acquires the surface's next frame, or null when there is none to render this tick (the surface is parked at zero size, occluded, or mid-resize): skip the frame. Throws when the surface was never configured or already has a frame out.</summary>
    public static RenderFrame? Acquire(RenderSurface surface)
    {
        RenderTexture? texture = surface.GetCurrentTexture();
        if (texture == null)
        {
            return null;
        }
        RenderTextureView view;
        try
        {
            view = texture.CreateView();
        }
        catch (Exception)
        {
            // Abandons the frame, which the next acquire reports; the exception says why.
            texture.Destroy();
            throw;
        }
        return new RenderFrame(surface, texture, view);
    }

    /// <summary>Presents the frame, once the work rendering it is submitted, and releases its view and texture.</summary>
    public void Present()
    {
        PresentAs(false);
    }

    /// <summary>As <see cref="Present"/>, for a frame shown while the game loads, before its own: a test or a tool that waits for the game's first frame waits past it.</summary>
    public void PresentLoading()
    {
        PresentAs(true);
    }

    private void PresentAs(bool loading)
    {
        if (presented)
        {
            throw new InvalidOperationException("the frame was already presented");
        }
        if (released)
        {
            throw new ObjectDisposedException(nameof(RenderFrame), "the frame was disposed unpresented, which abandoned it");
        }
        presented = true;
        try
        {
            if (loading)
            {
                Native.RenderSurfacePresentLoading(surface.Demesne, surface.Handle);
            }
            else
            {
                surface.Present();
            }
        }
        finally
        {
            Release();
        }
    }

    /// <summary>Releases the frame's view and texture; a frame not yet presented is abandoned unpresented. A no-op after Present.</summary>
    public void Dispose()
    {
        Release();
    }

    private void Release()
    {
        released = true;
        // Both idempotent, so Present followed by Dispose releases once.
        View.Destroy();
        Texture.Destroy();
    }
}
