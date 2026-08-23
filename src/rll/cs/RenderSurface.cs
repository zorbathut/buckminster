using System;
using Buckminster.Ffi;
using Buckminster.Rll.Ffi;
using Native = Buckminster.Rll.Ffi.Native;

namespace Buckminster;

// A window-backed render target. Construction goes through the per-host creation seam (the desktop host's window-to-surface export today; M7's canvas host adds its own path into the same class), hence the internal constructor; everything after creation is host-agnostic. Configure follows the window's resize events -- the RLL owns the surface, the window module just reports. Clear renders one solid-color frame (acquire/clear/submit/present in one call; M8 reshapes the frame API when draws exist). Destroy is idempotent; a surface left undestroyed is released at demesne teardown as a backstop, with a leak report -- destroy explicitly.
public sealed class RenderSurface
{
    private readonly RidDemesne demesne;
    private RidSurface handle;
    private bool destroyed;

    internal RenderSurface(RidDemesne demesne, RidSurface handle)
    {
        this.demesne = demesne;
        this.handle = handle;
    }

    // (Re)configures the surface to the given pixel size; call from the window's Resized event. A zero size parks the surface (the minimized state) -- frames skip until a nonzero reconfigure.
    public void Configure(uint width, uint height)
    {
        ThrowIfDestroyed();
        Native.RenderSurfaceConfigure(demesne, handle, width, height);
    }

    // Renders one frame clearing the surface to the given color (components in 0..1).
    public void Clear(double r, double g, double b, double a)
    {
        ThrowIfDestroyed();
        Native.RenderSurfaceClear(demesne, handle, r, g, b, a);
    }

    public void Destroy()
    {
        if (destroyed)
        {
            return;
        }
        destroyed = true;
        Native.RenderSurfaceDestroy(demesne, handle);
        handle = default;
    }

    private void ThrowIfDestroyed()
    {
        if (destroyed)
        {
            throw new InvalidOperationException("the render surface is destroyed");
        }
    }
}
