using System;
using Buckminster.Ffi;

namespace Buckminster;

// The multi-instantiable unit of render residency. Device/resources/window attachments arrive with the render layer -- until then the instance is deliberately near-empty, and this class exists to pin the handle lifecycle and the Current pattern. Simulation is further up the stack and not a demesne concern. Threading contract (PLAN.md): a single demesne's calls are externally synchronized; different demesnes may be driven concurrently from different threads. The usergame owns its demesne setup for now (the demo creates one).
public sealed class Demesne : IDisposable
{
    // Backing field for Current; ThreadStatic can't ride an auto-property.
    [ThreadStatic]
    private static Demesne? currentDemesne;

    // The thread-local ambient demesne. Deliberately dormant: nothing engine-side reads it yet -- it is host/test/game-settable, per-thread by design, and becomes the scoping/routing key when Render runs under a demesne.
    public static Demesne? Current
    {
        get { return currentDemesne; }
        set { currentDemesne = value; }
    }

    private RidDemesne handle;
    private bool disposed;

    // The raw handle for engine-internal layers in other assemblies (the RLL's generated exports take it); IVT-scoped, never public API.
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
