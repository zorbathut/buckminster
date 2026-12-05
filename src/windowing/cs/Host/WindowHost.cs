using Buckminster.Os;

namespace Buckminster.Host;

/// <summary>Host-facing access to a window.</summary>
public static class WindowHost
{
    /// <summary>The platform module backing the window, where other modules probe for optional capabilities with `is` (IPlatformRenderSurfaces, for one).</summary>
    public static IPlatformWindowing Platform(this Window window)
    {
        return window.Platform;
    }
}
