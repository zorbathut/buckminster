using System;

namespace Buckminster;

// A project with no code, run windowed: one window titled with the project's name, cleared to black, quitting on close. Internal because its shape is a stand-in for what project.xml's runtime sections will configure; it lives here, the lowest assembly with both windows and rendering, because every host runs it.
internal sealed class ModuleWindowDefault : IModule, IModuleRender
{
    private const uint Width = 1280;
    private const uint Height = 720;

    private readonly ModuleWindow moduleWindow;
    private readonly string title;
    private Window? window;
    private Demesne? demesne;
    private RenderContext? context;
    private RenderSurface? surface;
    // A null from CreateSurface (already logged) must not retry per frame.
    private bool surfaceAttempted;

    public ModuleWindowDefault(ModuleWindow moduleWindow, string title)
    {
        this.moduleWindow = moduleWindow;
        this.title = title;
    }

    public Type[] Dependencies
    {
        get { return new[] { typeof(ModuleWindow) }; }
    }

    public void Initialize()
    {
        demesne = new Demesne();
        Demesne.Current = demesne;
        context = new RenderContext(demesne);
        window = moduleWindow.CreateWindow(title, Width, Height);
        window.Resized += w => Configure(w);
        window.CloseRequested += w =>
        {
            w.Destroy();
            Engine.QueueExit();
        };
        // Surface-then-window: the surface goes from inside the window's teardown.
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
        if (context.Status == RenderInitStatus.Ready && !surfaceAttempted && window != null && !window.IsDestroyed)
        {
            surfaceAttempted = true;
            surface = context.CreateSurface(window);
            Configure(window);
        }
    }

    public void Render()
    {
        if (surface == null || context == null)
        {
            return;
        }
        using RenderFrame? frame = RenderFrame.Acquire(surface);
        if (frame == null)
        {
            // No frame to render (minimized, occluded, mid-resize).
            return;
        }
        RenderDevice device = context.Device;
        // Every frame object in a using, so an exception mid-frame releases them all; each Dispose is a no-op once its normal end (End, Finish, Present) ran.
        using RenderCommandEncoder encoder = device.CreateCommandEncoder();
        using RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = frame.View, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = new RenderColor { A = 1.0 } }],
        });
        pass.End();
        device.Queue.Submit([encoder.Finish()]);
        frame.Present();
    }

    private void Configure(Window window)
    {
        surface?.Configure(new RenderSurfaceConfiguration { Format = surface.PreferredFormat, Usage = RenderTextureUsage.RenderAttachment, Width = window.Width, Height = window.Height });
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
}
