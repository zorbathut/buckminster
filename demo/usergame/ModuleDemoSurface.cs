using System;

namespace Buckminster.Usergame.Demo;

// The windowed demo's render half: clears ModuleDemoWindowed's window to a fixed color every frame. Owns the windowed composition's demesne and publishes Demesne.Current.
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
    // A null from CreateSurface (already logged) must not retry per frame.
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
        window.Resized += Configure;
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
        if (surface == null || context == null)
        {
            return;
        }
        RenderTexture? frame = surface.GetCurrentTexture();
        if (frame == null)
        {
            // No frame to render (minimized, occluded, mid-resize).
            return;
        }
        RenderDevice device = context.Device;
        RenderTextureView view = frame.CreateView();
        RenderCommandEncoder encoder = device.CreateCommandEncoder();
        RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = view, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = new RenderColor { R = ClearRed, G = ClearGreen, B = ClearBlue, A = 1.0 } }],
        });
        pass.End();
        device.Queue.Submit([encoder.Finish()]);
        surface.Present();
        view.Destroy();
        frame.Destroy();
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
        surface = context!.CreateSurface(window);
        Configure(window);
    }

    private void Configure(Window window)
    {
        surface?.Configure(new RenderSurfaceConfiguration { Format = surface.PreferredFormat, Usage = RenderTextureUsage.RenderAttachment, Width = window.Width, Height = window.Height });
    }
}
