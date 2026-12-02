using System;
using Buckminster.Rll.Ffi;
using Native = Buckminster.Rll.Ffi.Native;

namespace Buckminster;

/// <summary>A demesne's render initialization: construction starts the async device requests, and Pump, called every frame for the context's lifetime, advances them; Status settles once it leaves Pending. Init never blocks, and failure is queryable through Status, never an exception; the log carries the diagnosis. Owns nothing and needs no Dispose: render state tears down with the demesne.</summary>
public sealed class RenderContext
{
    private readonly Demesne demesne;

    /// <summary>Where initialization stands as of the last Pump; Pending before the first.</summary>
    public RenderInitStatus Status { get; private set; } = RenderInitStatus.Pending;

    /// <summary>Starts render initialization on the demesne.</summary>
    public RenderContext(Demesne demesne)
    {
        this.demesne = demesne;
        Native.RenderInitStart(demesne.Handle);
    }

    /// <summary>Makes a surface presenting to the window, configured to its current size. Null, with the reason logged, when the window's platform can't present. Throws before Status is Ready. The caller owns the result: Destroy it before the window goes, which the window's Destroyed event is the place for.</summary>
    public RenderSurface? CreateSurface(Window window)
    {
        if (Status != RenderInitStatus.Ready)
        {
            throw new InvalidOperationException($"CreateSurface needs a Ready render context (status is {Status}); call it once Pump reports Ready");
        }
        if (window.IsDestroyed)
        {
            throw new InvalidOperationException($"CreateSurface on destroyed window {window.Id}");
        }
        if (window.Platform is not IPlatformRenderSurfaces surfaces)
        {
            Log.Error($"window {window.Id}'s platform ({window.Platform.GetType().Name}) can't make render surfaces; nothing will present to it");
            return null;
        }
        RidSurface rid = surfaces.CreateRenderSurface(window.NativeRid, demesne.Handle);
        if (rid.Raw == 0)
        {
            // The provider logged the reason.
            return null;
        }
        RenderSurface surface = new RenderSurface(demesne.Handle, rid);
        surface.Configure(window.Width, window.Height);
        return surface;
    }

    /// <summary>Advances initialization and updates Status. Call it every frame: it is cheap once Ready or Failed, and future async completions ride the same pump.</summary>
    public void Pump()
    {
        Status = Native.RenderPump(demesne.Handle);
    }
}
