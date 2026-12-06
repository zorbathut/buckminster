using System;
using Buckminster.Ffi;

namespace Buckminster;

// The multi-instantiable unit of render residency; simulation is not a demesne concern. The render layer hangs its per-demesne state (device, resources, surfaces) off it. Threading (ARCHITECTURE.md): a demesne is used only from the thread that created it, which the native side enforces on every host, refusing any other thread by name; different demesnes may run concurrently on their own threads. The composition owns its demesne setup for now: whichever module renders creates one.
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

    // Public through DemesneFfi.Handle.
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
