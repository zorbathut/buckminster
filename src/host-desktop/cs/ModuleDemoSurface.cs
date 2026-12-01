using System;
using Buckminster;
using Buckminster.Host.Desktop.Ffi;
using Buckminster.Rll.Ffi;
using Buckminster.Usergame.Demo;
// Aliased because both this assembly's and the RLL's generated plumbing name a Native class.
using HostNative = Buckminster.Host.Desktop.Ffi.Native;

namespace Buckminster.Host.Desktop;

// The windowed demo's render half. Host-side because the usergame assembly compiles into the wasm hosts and must not reference Buckminster.Rll until render symbols reach the wasm archive. Owns the windowed composition's demesne and publishes Demesne.Current.
internal sealed class ModuleDemoSurface : IModule, IModuleRender
{
    // tools/lib/windowsmoke.py's CLEAR_COLOR_LINEAR repeats this color, and the windowed smoke fails when the two disagree.
    private const double ClearRed = 0.25;
    private const double ClearGreen = 0.55;
    private const double ClearBlue = 0.35;

    private readonly ModuleDemoWindowed windowed;
    private Demesne? demesne;
    private RenderContext? context;
    private RenderSurface? surface;
    // A null from the seam (already logged) must not retry per frame.
    private bool surfaceAttempted;

    public ModuleDemoSurface(ModuleDemoWindowed windowed)
    {
        this.windowed = windowed;
    }

    public Type[] Dependencies
    {
        get { return new[] { typeof(ModuleDemoWindowed) }; }
    }

    public void Initialize()
    {
        demesne = new Demesne();
        Demesne.Current = demesne;
        context = new RenderContext(demesne);
        Window window = windowed.Window ?? throw new InvalidOperationException("ModuleDemoWindowed initialized without a window");
        window.Resized += w => surface?.Configure(w.Width, w.Height);
        // Cooperative close destroys the window from inside its own handlers; releasing the surface here keeps teardown surface-then-window.
        window.Destroyed += w =>
        {
            surface?.Destroy();
            surface = null;
        };
    }

    public void PumpEvents()
    {
        if (context == null || context.Status == RenderInitStatus.Failed)
        {
            return;
        }
        context.Pump();
        if (context.Status == RenderInitStatus.Ready && !surfaceAttempted)
        {
            surfaceAttempted = true;
            AttachSurface();
        }
    }

    public void Render()
    {
        surface?.Clear(ClearRed, ClearGreen, ClearBlue, 1.0);
    }

    public void Tick(double dt)
    {
    }

    public void Shutdown()
    {
        surface?.Destroy();
        surface = null;
        Demesne.Current = null;
        demesne?.Dispose();
        demesne = null;
        context = null;
    }

    private void AttachSurface()
    {
        Window window = windowed.Window!;
        if (window.IsDestroyed)
        {
            return;
        }
        RidSurface rid = HostNative.WindowRenderSurfaceCreate(window.NativeRid, demesne!.Handle);
        if (rid.Raw == 0)
        {
            // Already logged.
            return;
        }
        surface = new RenderSurface(demesne.Handle, rid);
        surface.Configure(window.Width, window.Height);
    }
}
