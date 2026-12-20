using Buckminster.Ffi;

namespace Buckminster.Os.Ffi;

/// <summary>binding-facing access to a window.</summary>
[ApiAudience(ApiAudiences.Binding)]
public static class WindowFfi
{
    /// <summary>The handle of the native window backing the window, as the platform minted it.</summary>
    public static RidWindow NativeRid(this Window window)
    {
        return window.NativeRid;
    }
}
