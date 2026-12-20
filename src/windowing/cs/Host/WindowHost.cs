using Buckminster.Ffi;
using Buckminster.Os;

namespace Buckminster.Host;

/// <summary>Host-facing access to a window.</summary>
[ApiAudience(ApiAudiences.Host)]
public static class WindowHost
{
    /// <summary>The platform module backing the window, where other modules probe for optional capabilities with `is` (IPlatformRenderSurfaces, for one).</summary>
    public static IPlatformWindowing Platform(this Window window)
    {
        return window.Platform;
    }

    /// <summary>The window's assistive-tech bridge, or null on a platform without one. For the window's one semantics writer, a UI bridge.</summary>
    public static WindowSemantics? Semantics(this Window window)
    {
        return window.Platform is IPlatformSemantics semantics ? new WindowSemantics(semantics, window) : null;
    }
}
