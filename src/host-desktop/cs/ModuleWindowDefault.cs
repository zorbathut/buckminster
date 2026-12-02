using System;

namespace Buckminster.Host.Desktop;

// A project with no code, run windowed: one window titled with the project's name, cleared to black, quitting on close. Internal because its shape is a stand-in for what project.xml's runtime sections will configure.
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
        window.Resized += w => surface?.Configure(w.Width, w.Height);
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
        }
    }

    public void Render()
    {
        surface?.Clear(0.0, 0.0, 0.0, 1.0);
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
