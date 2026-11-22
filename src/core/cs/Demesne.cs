using System;
using Buckminster.Ffi;

namespace Buckminster;

// The multi-instantiable unit of render residency; simulation is not a demesne concern. The render layer hangs its per-demesne state (device, resources, surfaces) off it. Threading (PLAN.md): one demesne's calls are externally synchronized; different demesnes may run concurrently on different threads. The composition owns its demesne setup for now (the windowed desktop demo's ModuleDemoSurface creates one).
public sealed class Demesne : IDisposable
{
    // Backing field for Current; ThreadStatic can't ride an auto-property.
    [ThreadStatic]
    private static Demesne? currentDemesne;

    // The thread-local ambient demesne. Nothing engine-side reads it yet; it becomes the scoping key once Render runs under a demesne.
    public static Demesne? Current
    {
        get { return currentDemesne; }
        set { currentDemesne = value; }
    }

    private RidDemesne handle;
    private bool disposed;

    // For engine-internal layers in other assemblies (the RLL's exports take it); never public API.
    internal RidDemesne Handle
    {
        get { return handle; }
    }

    public Demesne()
    {
        handle = Native.DemesneCreate();
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        Native.DemesneDestroy(handle);
        handle = default;
    }
}
