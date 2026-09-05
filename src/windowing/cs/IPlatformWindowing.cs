namespace Buckminster;

// The seam between ModuleWindow and a host's platform module (the desktop implementation lives in the host-desktop assembly, so this assembly can't name it): exactly the window operations ModuleWindow consumes, nothing speculative -- event delivery is core's separate IPlatformEventSource seam, consumed by ModuleEvents. Internal + InternalsVisibleTo by decision: platform providers are host assemblies, which are IVT'd; a future non-IVT'd provider is a named fence, not an accident.
internal interface IPlatformWindowing
{
    // Native window handles cross this seam as raw ulong rather than a typed RID: the generated handle type belongs to whichever host assembly exports the windowing functions, and this assembly cannot reference a host. The host-side implementation re-attaches the type immediately.
    ulong CreateNativeWindow(string title, uint width, uint height);

    void DestroyNativeWindow(ulong window);

    void SetNativeWindowTitle(ulong window, string title);
}
