namespace Buckminster;

// The seam between ModuleWindow and a host's platform module: exactly the window operations ModuleWindow consumes. Event delivery is core's separate IPlatformEventSource seam. Internal by decision: platform providers are host assemblies, which are IVT'd; a future non-IVT'd provider is a named fence, not an accident.
internal interface IPlatformWindowing
{
    // Raw ulong: the typed RidWindow, generated into this assembly, is not threaded through this seam yet. The host re-attaches the type immediately.
    ulong CreateNativeWindow(string title, uint width, uint height);

    void DestroyNativeWindow(ulong window);

    void SetNativeWindowTitle(ulong window, string title);
}
