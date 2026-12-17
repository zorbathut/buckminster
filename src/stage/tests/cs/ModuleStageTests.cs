using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Rll;
using Buckminster.Scene;
using Buckminster.Stage;
using NUnit.Framework;

namespace Buckminster.Tests.StageT;

// The stage over the offscreen rendering platform: its main window from its settings, its close policy, and its frame, which it clears and then hands its layers in order.
[TestFixture]
[RequiresGpu]
public class ModuleStageTests
{
    private static readonly TimeSpan bound = TimeSpan.FromSeconds(60);

    private sealed class Rig
    {
        public required WindowingHarness Harness { get; init; }
        public required ModulePlatformFakeRendering Platform { get; init; }
        public required ModuleStage Stage { get; init; }
        public required IModule[] Modules { get; init; }
    }

    private static Rig Compose(Action<StageSettings>? setUp = null)
    {
        ModulePlatformFakeRendering platform = new ModulePlatformFakeRendering();
        WindowingHarness harness = new WindowingHarness(platform);
        ModuleStage stage = new ModuleStage();
        stage.Settings.Title = "stage test";
        stage.Settings.Width = 32;
        stage.Settings.Height = 16;
        stage.Settings.Unit = WindowSizeUnit.Physical;
        setUp?.Invoke(stage.Settings);
        return new Rig { Harness = harness, Platform = platform, Stage = stage, Modules = harness.Modules.Append(stage).ToArray() };
    }

    // Iterates until the stage has presented a frame since its surface was last configured.
    private static async Task<Window> Presented(Rig rig, EngineScope scope)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            scope.IterateWithElapsed(0);
            Window window = rig.Stage.Window!;
            if (rig.Platform.HasPresented(window))
            {
                return window;
            }
            Assert.That(clock.Elapsed, Is.LessThan(bound), "the stage never presented a frame");
            await TestTurn.Next();
        }
    }

    // Records each draw in a shared journal, and clears the frame to its color when it has one.
    private sealed class LayerFake : IStageLayer
    {
        private readonly string name;
        private readonly List<string> journal;
        private readonly Color? color;

        public LayerFake(string name, List<string> journal, Color? color = null)
        {
            this.name = name;
            this.journal = journal;
            this.color = color;
        }

        public void Draw(in StageFrame frame)
        {
            journal.Add($"{name} {frame.Width}x{frame.Height}");
            if (color is Color clear)
            {
                using RenderPassEncoder pass = frame.Encoder.BeginRenderPass(new RenderPassDescriptor
                {
                    ColorAttachments = [new RenderPassColorAttachment { View = frame.View, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = clear }],
                });
                pass.End();
            }
        }
    }

    [Test]
    public void TheMainWindowFollowsTheSettings()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        Window window = rig.Harness.Windows.Single();
        Assert.That(rig.Stage.Window, Is.SameAs(window));
        Assert.That((window.Title, window.Width, window.Height), Is.EqualTo(("stage test", 32u, 16u)));
    }

    // The project name is a process-wide runtime option, which engine test processes don't have (the tooling sets it for a project's executables and tests), so each test that sets it clears it on both sides.
    private const string ProjectNameOption = "Buckminster.ProjectName";

    [SetUp]
    [TearDown]
    public void ClearProjectName()
    {
        AppContext.SetData(ProjectNameOption, null);
    }

    [Test]
    public void NoTitle_TakesTheProjectsName()
    {
        AppContext.SetData(ProjectNameOption, "[stage test project]");
        Rig rig = Compose(settings => settings.Title = null);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        Assert.That(rig.Stage.Window!.Title, Is.EqualTo("[stage test project]"));
    }

    // Refused before the stage has made anything, since a module whose Initialize threw gets no Shutdown.
    [Test]
    public void NoTitleAndNoProjectName_RefusesToInitialize()
    {
        Rig rig = Compose(settings => settings.Title = null);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Assert.Throws<InvalidOperationException>(Engine.PumpEvents);
        Assert.That(Demesne.Current, Is.Null);
        Assert.That(rig.Harness.Windows, Is.Empty);
    }

    [Test]
    public void Settings_RefuseWritesOnceInitialized()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        Assert.Throws<InvalidOperationException>(() => rig.Stage.Settings.Width = 64);
    }

    [Test]
    public async Task AFrame_IsClearedToBlack()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Window window = await Presented(rig, scope);
        Image<Rgba8> image = await rig.Platform.Capture(window);
        Assert.That(image.Pixels.ToArray().Distinct(), Is.EqualTo(new[] { new Rgba8(0, 0, 0, 255) }));
    }

    [Test]
    public async Task Layers_DrawInOrderThenAddedOrder_IntoTheFrame()
    {
        Rig rig = Compose();
        List<string> journal = new List<string>();
        rig.Stage.AddLayer(new LayerFake("late", journal, Color.Linear(0f, 1f, 0f, 1f)), 10);
        rig.Stage.AddLayer(new LayerFake("early", journal), -5);
        rig.Stage.AddLayer(new LayerFake("tie", journal), 10);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Window window = await Presented(rig, scope);
        Assert.That(journal.Take(3), Is.EqualTo(new[] { "early 32x16", "late 32x16", "tie 32x16" }));
        // The last layer to clear decides the frame: the green "late" one, after the stage's black.
        Image<Rgba8> image = await rig.Platform.Capture(window);
        Assert.That(image.Pixels.ToArray().Distinct(), Is.EqualTo(new[] { new Rgba8(0, 255, 0, 255) }));
    }

    [Test]
    public async Task ARemovedLayer_DrawsNoMore()
    {
        Rig rig = Compose();
        List<string> journal = new List<string>();
        LayerFake layer = new LayerFake("layer", journal);
        rig.Stage.AddLayer(layer, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        await Presented(rig, scope);
        // A layer that stays, so the frame after the removal is known to have drawn.
        rig.Stage.AddLayer(new LayerFake("stays", journal), 1);
        rig.Stage.RemoveLayer(layer);
        journal.Clear();
        scope.IterateWithElapsed(0);
        Assert.That(journal, Is.EqualTo(new[] { "stays 32x16" }));
        Assert.Throws<InvalidOperationException>(() => rig.Stage.RemoveLayer(layer));
    }

    [Test]
    public void ALayer_IsAddedOnce()
    {
        Rig rig = Compose();
        LayerFake layer = new LayerFake("layer", new List<string>());
        rig.Stage.AddLayer(layer, 0);
        Assert.Throws<InvalidOperationException>(() => rig.Stage.AddLayer(layer, 1));
    }

    [Test]
    public async Task AResize_ReconfiguresTheFrame()
    {
        Rig rig = Compose();
        List<string> journal = new List<string>();
        rig.Stage.AddLayer(new LayerFake("layer", journal), 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Window window = await Presented(rig, scope);
        rig.Harness.PushResized(window, 20, 10);
        Window same = await Presented(rig, scope);
        Assert.That(same, Is.SameAs(window));
        Assert.That(journal.Last(), Is.EqualTo("layer 20x10"));
    }

    // The stage acts on a close after the game's own handlers, which see a live window.
    [Test]
    public void Close_ByDefault_GameHandlersSeeTheWindowLive()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        Window window = rig.Stage.Window!;
        bool liveInHandler = false;
        window.CloseRequested += w => liveInHandler = !w.IsDestroyed;
        rig.Harness.PushCloseRequested(window);
        scope.IterateWithElapsed(0);
        Assert.That(liveInHandler, Is.True);
        Assert.That(window.IsDestroyed, Is.True);
    }

    [Test]
    public void Close_ByDefault_DestroysTheWindowAndQuits()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        Window window = rig.Stage.Window!;
        rig.Harness.PushCloseRequested(window);
        scope.IterateWithElapsed(0);
        Assert.That(window.IsDestroyed, Is.True);
        Assert.That(Engine.ExitQueued, Is.True);
    }

    [Test]
    public void Close_None_LeavesTheWindowToTheGame()
    {
        Rig rig = Compose(settings => settings.Close = StageClose.None);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        Window window = rig.Stage.Window!;
        rig.Harness.PushCloseRequested(window);
        scope.IterateWithElapsed(0);
        Assert.That(window.IsDestroyed, Is.False);
        Assert.That(Engine.ExitQueued, Is.False);
        // The game's own close path: destroying the main window quits.
        window.Destroy();
        Assert.That(Engine.ExitQueued, Is.True);
    }

    [Test]
    public void ALostMainWindow_Quits()
    {
        Rig rig = Compose(settings => settings.Close = StageClose.None);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        Window window = rig.Stage.Window!;
        rig.Harness.PushLost(window);
        scope.IterateWithElapsed(0);
        Assert.That(window.IsDestroyed, Is.True);
        Assert.That(Engine.ExitQueued, Is.True);
    }

    // The engine's teardown destroys the window after the stage has gone, which is no quit and must not touch the stage's released surface.
    [Test]
    public async Task Shutdown_LeavesTheWindowToModuleWindow()
    {
        Rig rig = Compose();
        Window window;
        using (EngineScope scope = new EngineScope(modules: rig.Modules))
        {
            window = await Presented(rig, scope);
        }
        Assert.That(window.IsDestroyed, Is.True);
        Assert.That(rig.Stage.Context, Is.Null);
        Assert.That(Engine.ExitQueued, Is.False);
    }

    // Destroys the main window from inside its Draw, as a layer checking for Escape there would.
    private sealed class LayerDestroying : IStageLayer
    {
        public void Draw(in StageFrame frame)
        {
            frame.Window.Destroy();
        }
    }

    // The frame is out, and its surface can't go before it is presented, so the stage refuses rather than present to a window that is gone.
    [Test]
    public async Task AMainWindowDestroyedMidFrame_IsRefused()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        await Presented(rig, scope);
        rig.Stage.AddLayer(new LayerDestroying(), 0);
        // The refused frame is abandoned unpresented, which the surface reports when the stage releases it at shutdown.
        scope.Expect(LogLevel.Error, record => record.File.EndsWith("/surface.rs", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => scope.IterateWithElapsed(0));
    }

    [Test]
    public void From_FindsTheBootedStage()
    {
        ModuleStage stage = new ModuleStage();
        UsergameContext context = new UsergameContext("proj", new IModule[] { new ModuleWindow() }, new IModule[] { stage });
        Assert.That(ModuleStage.From(context), Is.SameAs(stage));
    }

    [Test]
    public void From_Unlisted_SaysWhatToDo()
    {
        Assert.That(() => ModuleStage.From(new UsergameContext("proj", new IModule[] { new ModuleWindow() }, Array.Empty<IModule>())), Throws.InvalidOperationException.With.Message.Contains("stage package"));
    }

    // The main window's events reach the trees as each tick's input.
    [Test]
    public void TheTrees_ReadTheMainWindowsInput()
    {
        Rig rig = Compose();
        KeyWatcher watcher = new KeyWatcher();
        rig.Stage.Scene.Add(watcher, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        rig.Harness.PushKey(rig.Stage.Window!, new KeyEventData(KeyCode.Space, default, true, false, false, KeyModifiers.None));
        scope.IterateWithElapsed(MainLoop.FixedStep);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(watcher.Seen, Is.EqualTo(new[] { "pressed=True held=True", "pressed=False held=True" }));
    }

    // The mouse, and the view following the window's size.
    [Test]
    public void TheTrees_ReadTheMainWindowsMouseAndView()
    {
        Rig rig = Compose();
        KeyWatcher watcher = new KeyWatcher();
        rig.Stage.Scene.Add(watcher, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        Window window = rig.Stage.Window!;
        rig.Harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, true, false, new Vector2F(5, 6), KeyModifiers.None));
        rig.Harness.PushMouseWheel(window, new MouseWheelEventData(new Vector2F(0, 2), new Vector2F(7, 8), KeyModifiers.None));
        rig.Harness.PushResized(window, 20, 10);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        rig.Harness.PushMouseInsideChanged(window, false);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(watcher.Mouse, Is.EqualTo(new[] { "left=True pointer=(7, 8) wheel=(0, 2) view=(20, 10)", "left=False pointer= wheel=(0, 0) view=(20, 10)" }));
    }

    // Sim code reading the window live is refused: its input is the tick's frame.
    [Test]
    public void ATreeReadingTheWindowLive_IsRefused()
    {
        Rig rig = Compose();
        KeyWatcher watcher = new KeyWatcher { Live = rig.Stage };
        rig.Stage.Scene.Add(watcher, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        Assert.That(() => scope.IterateWithElapsed(MainLoop.FixedStep), Throws.InvalidOperationException.With.Message.Contains("Node.Input"));
    }
}

// Journals what each tick's input says about Space; reads the stage's window live when given the stage.
public class KeyWatcher : Node2D
{
    public List<string> Seen = new List<string>();
    public List<string> Mouse = new List<string>();
    public ModuleStage? Live;

    protected override void Tick(double dt)
    {
        if (Live != null)
        {
            _ = Live.Window!.IsKeyHeld(KeyCode.Space);
        }
        Seen.Add($"pressed={Input.IsKeyPressed(KeyCode.Space)} held={Input.IsKeyHeld(KeyCode.Space)}");
        Mouse.Add($"left={Input.IsMouseButtonPressed(MouseButton.Left)} pointer={(Input.Pointer is Vector2F at ? $"({at.X}, {at.Y})" : "")} wheel=({Input.Wheel.X}, {Input.Wheel.Y}) view=({Input.View.X}, {Input.View.Y})");
    }
}
