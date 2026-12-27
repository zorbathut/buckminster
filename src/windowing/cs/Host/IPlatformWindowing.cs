using Buckminster.Ffi;
using Buckminster.Os;
using Buckminster.Os.Ffi;

namespace Buckminster.Host;

/// <summary>A platform's native windows, which the boot list's ModuleWindow creates and destroys through: exactly the window operations it consumes. A host's platform module implements it; event delivery is the separate IPlatformEventSource.</summary>
[ApiAudience(ApiAudiences.Host)]
public interface IPlatformWindowing
{
    /// <summary>Whether this platform has windows at all: false on a headless run, where <see cref="CreateNativeWindow"/> refuses. Fixed for the life of the platform. Modules read it as ModuleWindow.CanCreateWindows.</summary>
    bool CanCreateWindows { get; }

    /// <summary>A new native window of <paramref name="width"/> x <paramref name="height"/> in <paramref name="unit"/>, its handle minted by the platform's window allocator, with its client size in physical pixels and its display scale as best known at creation. A later difference is reported as an event, so the platform's tracking must start from these same values.</summary>
    NativeWindowCreated CreateNativeWindow(string title, uint width, uint height, WindowSizeUnit unit);

    /// <summary>Destroys a native window this platform created.</summary>
    void DestroyNativeWindow(RidWindow window);

    /// <summary>Retitles a native window this platform created.</summary>
    void SetNativeWindowTitle(RidWindow window, string title);

    /// <summary>Feeds a native window's text agent the field being edited in it, or null when nothing is. Called only when the state changes.</summary>
    void SetNativeTextInput(RidWindow window, Buckminster.Input.TextInputState? state);
}

/// <summary>A native window as its creation knew it: its handle, its client size in physical pixels, its display scale (physical pixels per logical pixel, finite and positive) and its safe area (Window.SafeArea; default for none, or none known yet).</summary>
[ApiAudience(ApiAudiences.Host)]
public readonly record struct NativeWindowCreated(RidWindow Window, uint Width, uint Height, float Scale, Insets SafeArea);
