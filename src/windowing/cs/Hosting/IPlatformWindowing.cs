using Buckminster.Windowing.Ffi;

namespace Buckminster.Hosting;

/// <summary>A platform's native windows, which the boot list's ModuleWindow creates and destroys through: exactly the window operations it consumes. A host's platform module implements it; event delivery is the separate IPlatformEventSource.</summary>
public interface IPlatformWindowing
{
    /// <summary>A new native window, its handle minted by the platform's window allocator.</summary>
    RidWindow CreateNativeWindow(string title, uint width, uint height);

    /// <summary>Destroys a native window this platform created.</summary>
    void DestroyNativeWindow(RidWindow window);

    /// <summary>Retitles a native window this platform created.</summary>
    void SetNativeWindowTitle(RidWindow window, string title);
}
