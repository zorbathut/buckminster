using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Rhl;
using Buckminster.Rll;
using Buckminster.Scene;

namespace Buckminster.Stage;

/// <summary>The stage: a project's game shell, its scene trees and its main window and what presents to it, so a game writes only its nodes and its drawing. Every project that lists the stage package boots it; a game finds it with <see cref="From"/>. It owns the run's scene trees (<see cref="Scene"/>), which it ticks ahead of the game's modules, each tick with the main window's input as one <see cref="InputFrame"/>. On a run with windows (ModuleWindow.CanCreateWindows) it also owns the render residency (a <see cref="Demesne"/>, published as <see cref="Demesne.Current"/>, and its <see cref="RenderContext"/>), the one <see cref="Rhl.Renderer"/> every layer shares, the main window with its close policy (<see cref="StageSettings"/>), and the main window's frame: each frame it clears to black, then calls its layers in order. Destroying the main window, however it happens, quits. On a run with no windows it has no window, no render residency and no frame: its layers are kept and never drawn, its settings do nothing, its trees tick with <see cref="InputFrame.Empty"/>, and nothing in it quits, so the game queues exit.</summary>
public sealed class ModuleStage : IModule, IModuleRender
{
    // The runtime option the generated project glue sets (tools/lib/projectgen.py).
    private const string ProjectNameOption = "Buckminster.ProjectName";

    // In the order added, which the stable sort in Reorder keeps among equal orders.
    private readonly List<(IStageLayer Layer, int Order)> layers = new List<(IStageLayer, int)>();
    // The layers in draw order, rebuilt when they change, so a layer added or removed mid-frame takes effect next frame.
    private IStageLayer[] drawOrder = Array.Empty<IStageLayer>();
    private Demesne? demesne;
    private RenderSurface? surface;
    private Renderer? renderer;
    // A null from CreateSurface (already logged) must not retry per frame.
    private bool surfaceAttempted;
    // A close request the stage's policy acts on once every handler has seen it.
    private bool closeRequested;
    // Set while the layers draw, when the main window can't go: its frame is out, and must be presented before its surface goes.
    private bool drawing;
    // The main window's input, sampled per tick; null on a run with no windows.
    private InputSampler? sampler;

    /// <summary>The main window's settings, set before boot.</summary>
    public StageSettings Settings { get; } = new StageSettings();

    /// <summary>The run's scene trees, which the stage starts at its initialization and ticks each tick before the game's modules. Add the game's trees to it before boot or any time after.</summary>
    public SceneTrees Scene { get; } = new SceneTrees();

    /// <summary>The main window; null before the stage initializes and on a run with no windows. Stays set once destroyed.</summary>
    public Window? Window { get; private set; }

    /// <summary>The stage's render context; null before the stage initializes and on a run with no windows. Its <see cref="RenderContext.Status"/> says whether rendering came up.</summary>
    public RenderContext? Context { get; private set; }

    Type[] IModule.Dependencies
    {
        get { return new[] { typeof(ModuleWindow) }; }
    }

    /// <summary>The stage the host booted for this project, for a usergame to set up before boot and hand to its modules. Throws with what to do when the project doesn't list the stage package.</summary>
    public static ModuleStage From(UsergameContext context)
    {
        ModuleStage? stage = context.PackageModules.OfType<ModuleStage>().SingleOrDefault();
        if (stage == null)
        {
            throw new InvalidOperationException($"{context.ProjectName} needs the stage: list the stage package in its project.xml");
        }
        return stage;
    }

    /// <summary>Adds a layer that draws into every frame of the main window from the next frame on, in ascending <paramref name="order"/>, and in the order added among equal orders. A layer is added once. On a run with no windows it's kept and never drawn.</summary>
    public void AddLayer(IStageLayer layer, int order)
    {
        if (layers.Any(entry => entry.Layer == layer))
        {
            throw new InvalidOperationException($"layer {layer.GetType().Name} is already on the stage");
        }
        layers.Add((layer, order));
        Reorder();
    }

    /// <summary>Removes a layer added with <see cref="AddLayer"/>; it draws no frame after the current one.</summary>
    public void RemoveLayer(IStageLayer layer)
    {
        if (layers.RemoveAll(entry => entry.Layer == layer) == 0)
        {
            throw new InvalidOperationException($"layer {layer.GetType().Name} isn't on the stage");
        }
        Reorder();
    }

    void IModule.Initialize()
    {
        Settings.Freeze();
        // What can refuse (a tree's hook, no title) refuses before anything needs releasing, since a module whose Initialize threw gets no Shutdown. The trees' hooks run with no window yet, and can't read one anyway (SimLockout).
        Scene.Start();
        ModuleWindow windows = Engine.Module<ModuleWindow>();
        if (!windows.CanCreateWindows)
        {
            return;
        }
        Window window = windows.CreateWindow(Settings.Title ?? ProjectName(), Settings.Width, Settings.Height, Settings.Unit);
        Window = window;
        window.CloseRequested += OnCloseRequested;
        window.Resized += Configure;
        window.SafeAreaChanged += OnSafeAreaChanged;
        window.Destroyed += OnDestroyed;
        sampler = new InputSampler();
        sampler.SetView(window.Width, window.Height);
        sampler.SetSafeArea(window.SafeArea);
        window.Key += OnKey;
        window.MouseButton += OnMouseButton;
        window.MouseMoved += OnMouseMoved;
        window.MouseWheel += OnMouseWheel;
        window.MouseInsideChanged += OnMouseInsideChanged;
        window.Touch += OnTouch;
        demesne = new Demesne();
        Demesne.Current = demesne;
        Context = new RenderContext(demesne);
    }

    void IModule.PumpEvents()
    {
        // The platform's modules dispatch this pump's events before the stage pumps, so every game handler has seen the request by now, and one that destroyed the window has made this a no-op.
        if (closeRequested)
        {
            closeRequested = false;
            Window?.Destroy();
        }
        // Every event of this pump has been dispatched.
        sampler?.EndPump();
        if (Context == null || Context.Status == RenderInitStatus.Failed)
        {
            return;
        }
        Context.Pump();
        if (Context.Status == RenderInitStatus.Ready && !surfaceAttempted && Window != null && !Window.IsDestroyed)
        {
            surfaceAttempted = true;
            surface = Context.CreateSurface(Window);
            if (surface != null)
            {
                renderer = new Renderer(Context);
                Configure(Window);
            }
        }
    }

    void IModule.Tick(double dt)
    {
        Scene.Tick(dt, sampler?.NextTick() ?? InputFrame.Empty);
    }

    void IModuleRender.Render()
    {
        if (surface == null || renderer == null || Context == null || Window == null)
        {
            return;
        }
        renderer.Pump();
        using RenderFrame? frame = RenderFrame.Acquire(surface);
        if (frame == null)
        {
            // No frame to render (minimized, occluded, mid-resize).
            return;
        }
        RenderDevice device = Context.Device;
        // Every frame object in a using, so an exception mid-frame releases them all; each Dispose is a no-op once its normal end (End, Finish, Present) ran.
        using RenderCommandEncoder encoder = device.CreateCommandEncoder();
        using (RenderPassEncoder clear = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = frame.View, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = Color.Linear(0f, 0f, 0f, 1f) }],
        }))
        {
            clear.End();
        }
        StageFrame stageFrame = new StageFrame(renderer, encoder, frame.View, frame.Format, frame.Texture.Width, frame.Texture.Height, Window);
        drawing = true;
        try
        {
            foreach (IStageLayer layer in drawOrder)
            {
                layer.Draw(in stageFrame);
            }
        }
        finally
        {
            drawing = false;
        }
        device.Queue.Submit([encoder.Finish()]);
        frame.Present();
    }

    void IModule.Shutdown()
    {
        // The window outlives the stage (ModuleWindow shuts down after it), so its handlers go first: its destruction then is the engine's teardown, not a quit.
        if (Window != null)
        {
            Window.CloseRequested -= OnCloseRequested;
            Window.Resized -= Configure;
            Window.SafeAreaChanged -= OnSafeAreaChanged;
            Window.Destroyed -= OnDestroyed;
            Window.Key -= OnKey;
            Window.MouseButton -= OnMouseButton;
            Window.MouseMoved -= OnMouseMoved;
            Window.MouseWheel -= OnMouseWheel;
            Window.MouseInsideChanged -= OnMouseInsideChanged;
            Window.Touch -= OnTouch;
        }
        surface?.Destroy();
        surface = null;
        surfaceAttempted = false;
        // The layers' modules depend on the stage, so they shut down first and have released what they made with the renderer.
        renderer?.Dispose();
        renderer = null;
        Demesne.Current = null;
        demesne?.Dispose();
        demesne = null;
        Context = null;
    }

    private static string ProjectName()
    {
        if (AppContext.GetData(ProjectNameOption) is not string name || name.Length == 0)
        {
            throw new InvalidOperationException($"the stage's main window has no title: this process has no project name ({ProjectNameOption}, which the tooling sets for a project), so set StageSettings.Title");
        }
        return name;
    }

    private void Reorder()
    {
        drawOrder = layers.OrderBy(entry => entry.Order).Select(entry => entry.Layer).ToArray();
    }

    // Acted on at the stage's next pump, after the game's own handlers: the stage boots before the game, so its handler runs first, and destroying the window here would hand every game handler a destroyed window.
    private void OnCloseRequested(Window window)
    {
        if (Settings.Close == StageClose.Quit)
        {
            closeRequested = true;
        }
    }

    // Surface-then-window: the surface goes from inside the window's teardown. However the main window went (closed, destroyed by the game, lost), the run is over.
    private void OnDestroyed(Window window)
    {
        if (drawing)
        {
            throw new InvalidOperationException("a layer destroyed the stage's main window while drawing into its frame; destroy it outside Draw, from an input handler or a Tick");
        }
        surface?.Destroy();
        surface = null;
        Engine.QueueExit();
    }

    private void OnKey(Window window, KeyEventData key)
    {
        sampler!.AddKey(key);
    }

    private void OnMouseButton(Window window, MouseButtonEventData button)
    {
        sampler!.AddMouseButton(button);
    }

    private void OnMouseMoved(Window window, MouseMoveEventData move)
    {
        sampler!.AddMouseMove(move);
    }

    private void OnMouseWheel(Window window, MouseWheelEventData turn)
    {
        sampler!.AddMouseWheel(turn);
    }

    private void OnMouseInsideChanged(Window window, bool inside)
    {
        sampler!.SetMouseInside(inside);
    }

    private void OnTouch(Window window, TouchEventData touch)
    {
        sampler!.AddTouch(touch);
    }

    private void OnSafeAreaChanged(Window window)
    {
        sampler!.SetSafeArea(window.SafeArea);
    }

    private void Configure(Window window)
    {
        sampler!.SetView(window.Width, window.Height);
        surface?.Configure(new RenderSurfaceConfiguration { Format = surface.PreferredFormat, Usage = RenderTextureUsage.RenderAttachment, Width = window.Width, Height = window.Height });
    }
}
