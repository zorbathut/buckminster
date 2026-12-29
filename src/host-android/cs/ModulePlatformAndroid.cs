using System;
using Buckminster.Ffi;
using Buckminster.Host.Android.Ffi;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Os.Ffi;
using Buckminster.Rll.Ffi;
// Aliased because both this assembly's and windowing's generated plumbing name a Native class.
using Native = Buckminster.Host.Android.Ffi.Native;

namespace Buckminster.Host.Android;

// The managed face of this assembly's Rust half (src/host-android/rust), whose state is the process's one app, on the engine's thread. Implements core's IPlatformEventSource seam for ModuleEvents, windowing's IPlatformWindowing seam for ModuleWindow and its IPlatformBackground capability, the RLL's IPlatformRenderSurfaces capability, and gamepads, of which it reports none yet.
internal sealed class ModulePlatformAndroid : IModule, IPlatformEventSource, IPlatformWindowing, IPlatformBackground, IPlatformRenderSurfaces, IPlatformGamepads
{
    private readonly IAndroidApp app;
    private bool textInputRefused;

    public ModulePlatformAndroid(IAndroidApp app)
    {
        this.app = app;
    }

    public Type[] Dependencies
    {
        get { return Type.EmptyTypes; }
    }

    public void Initialize()
    {
    }

    public void Shutdown()
    {
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
    }

    // Queued as the UI thread's reports were taken, between frames.
    void IPlatformEventSource.Pump()
    {
    }

    (uint Written, uint Remaining) IPlatformEventSource.Poll(Span<byte> buffer)
    {
        return Native.AndroidEventsPoll(buffer);
    }

    bool IPlatformWindowing.CanCreateWindows
    {
        get { return true; }
    }

    // The system sizes an app's window, so the size asked for has no say.
    NativeWindowCreated IPlatformWindowing.CreateNativeWindow(string title, uint width, uint height, WindowSizeUnit unit)
    {
        (RidWindow window, uint actualWidth, uint actualHeight, float scale, uint left, uint top, uint right, uint bottom) = Native.AndroidWindowCreate();
        app.SetTitle(title);
        return new NativeWindowCreated(window, actualWidth, actualHeight, scale, new Insets((int)left, (int)top, (int)right, (int)bottom));
    }

    void IPlatformWindowing.DestroyNativeWindow(RidWindow window)
    {
        Native.AndroidWindowDestroy(window);
    }

    void IPlatformWindowing.SetNativeWindowTitle(RidWindow window, string title)
    {
        Native.AndroidWindowCheck(window);
        app.SetTitle(title);
    }

    void IPlatformWindowing.SetNativeTextInput(RidWindow window, TextInputState? state)
    {
        if (state.HasValue && !textInputRefused)
        {
            textInputRefused = true;
            Log.Warn("a text field was focused, but the Android host has no text input yet, so no keyboard appears and nothing can be typed");
        }
    }

    void IPlatformBackground.EnterBackground()
    {
        app.EnterBackground();
    }

    RidSurface IPlatformRenderSurfaces.CreateRenderSurface(RidWindow window, RidDemesne demesne)
    {
        return Native.AndroidWindowRenderSurfaceCreate(window, demesne);
    }

    void IPlatformGamepads.StartGamepads()
    {
        // No warning: every project with the gamepad package starts them, whether or not its player has one.
        Log.Info("the Android host reads no gamepads yet, so none will connect");
    }

    void IPlatformGamepads.StopGamepads()
    {
    }
}
