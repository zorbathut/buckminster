using System;
using Buckminster;
using Buckminster.Host.Desktop.Ffi;
using Buckminster.Rll.Ffi;
using Buckminster.Usergame.Demo;
// Aliased because both this assembly's and the RLL's generated plumbing name a Native class.
using HostNative = Buckminster.Host.Desktop.Ffi.Native;

namespace Buckminster.Host.Desktop;

// The windowed demo's render half, host-side of necessity: the usergame assembly compiles into the wasm hosts and must not reference Buckminster.Rll before M7 puts render symbols in the wasm archive. Owns the windowed composition's demesne (publishing Demesne.Current, mirroring ModuleDemoClock's pattern in the headless composition), pumps render init to Ready, attaches a surface to the demo window, reconfigures it on resize, and clears it to a color every frame -- the M6 "colored window that survives resize" done-when.
public sealed class ModuleDemoSurface : IModule, IModuleRender
{
    private readonly ModuleDemoWindowed windowed;
    private Demesne? demesne;
    private RenderContext? context;
    private RenderSurface? surface;
    // One attach attempt: a fail-soft null from the seam (the reason is already logged) must not retry per frame.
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
        window.Resized += (w, width, height) => surface?.Configure(width, height);
        // Cooperative close destroys the window from inside its own handlers; releasing the surface here is what keeps teardown surface-then-window.
        window.Destroyed += w =>
        {
            surface?.Destroy();
            surface = null;
        };
    }

    public void PumpEvents()
    {
        if (context == null || context.IsFailed)
        {
            return;
        }
        context.Pump();
        if (context.IsReady && !surfaceAttempted)
        {
            surfaceAttempted = true;
            AttachSurface();
        }
    }

    public void Render()
    {
        surface?.Clear(0.25, 0.55, 0.35, 1.0);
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
        RidSurface rid = HostNative.WindowRenderSurfaceCreate(new RidWindow(window.NativeRid), demesne!.Handle);
        if (rid.Raw == 0)
        {
            // Fail-soft from the seam; the causal log record already delivered.
            return;
        }
        surface = new RenderSurface(demesne.Handle, rid);
        surface.Configure(window.Width, window.Height);
    }
}
