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

    // Iterates until the engine is ready, the stage and so the GPU with it.
    private static async Task Started(EngineScope scope)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (!Engine.IsReady)
        {
            scope.IterateWithElapsed(0);
            Assert.That(clock.Elapsed, Is.LessThan(bound), "the stage never started");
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

    // Starts after the stage, as the usergame's module does, and does there what a game would in Started.
    private sealed class ModuleGame : IModule, IModuleStart
    {
        public required Action OnStart { get; init; }

        // How many more starts it takes, for a load in steps.
        public int StepsLeft { get; set; }

        public Type[] Dependencies
        {
            get { return new[] { typeof(ModuleStage) }; }
        }

        public void Initialize()
        {
        }

        public bool Start()
        {
            OnStart();
            return --StepsLeft < 0;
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
    }

    [Test]
    public async Task TheGameLoads_WithTheRenderer_BehindAFrame_BeforeAnyTick()
    {
        Rig rig = Compose();
        KeyWatcher watcher = new KeyWatcher();
        rig.Stage.Scene.Add(watcher, 0);
        List<string> journal = new List<string>();
        Rhl.Texture? loaded = null;
        int starts = 0;
        ModuleGame game = new ModuleGame
        {
            OnStart = () =>
            {
                ++starts;
                Rhl.Renderer renderer = rig.Stage.Renderer;
                loaded = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8Unorm, new byte[4], Rhl.TextureContents.Data);
                journal.Add($"can draw={renderer.CanDraw} shown={rig.Platform.HasPresentedLoading(rig.Stage.Window!)} trees={rig.Stage.Scene.Trees.Count} ticks={watcher.Seen.Count}");
            },
        };
        Rhl.Renderer? drawn = null;
        rig.Stage.AddLayer(new LayerCalling { OnDraw = renderer => drawn = renderer }, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules.Append(game).ToArray());
        scope.IterateWithElapsed(1);
        Assert.That(rig.Stage.Window, Is.Not.Null, "the window doesn't wait for the GPU");
        Assert.Throws<InvalidOperationException>(() => _ = rig.Stage.Renderer);
        while (!Engine.IsReady)
        {
            // Never early, however far the GPU has come.
            Assert.That(() => rig.Stage.Renderer, starts == 0 ? Throws.InvalidOperationException : Throws.Nothing);
            scope.IterateWithElapsed(0);
            await TestTurn.Next();
        }
        Assert.That(journal, Is.EqualTo(new[] { "can draw=True shown=True trees=1 ticks=0" }));
        await Presented(rig, scope);
        Assert.That(drawn, Is.SameAs(rig.Stage.Renderer));
        loaded!.Dispose();
    }

    private sealed class LayerCalling : IStageLayer
    {
        public required Action<Rhl.Renderer> OnDraw { get; init; }

        public void Draw(in StageFrame frame)
        {
            OnDraw(frame.Renderer);
        }
    }

    // Iterates until the stage has shown what it does while the game loads, before the load.
    private static async Task<Image<Rgba8>> Loading(Rig rig, EngineScope scope)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (rig.Stage.Window == null || !rig.Platform.HasPresentedLoading(rig.Stage.Window))
        {
            scope.IterateWithElapsed(0);
            Assert.That(clock.Elapsed, Is.LessThan(bound), "the stage never showed a loading frame");
            await TestTurn.Next();
        }
        Assert.That(Engine.IsReady, Is.False);
        return await rig.Platform.Capture(rig.Stage.Window);
    }

    // Left half red, right half blue at half alpha, larger than the windows it's shown in.
    private static Image<Rgba8> Picture()
    {
        Image<Rgba8> picture = new Image<Rgba8>(64, 32);
        for (int i = 0; i < 64 * 32; ++i)
        {
            picture.Pixels[i] = i % 64 < 32 ? new Rgba8(255, 0, 0, 255) : new Rgba8(0, 0, 255, 128);
        }
        return picture;
    }

    // Shown whole and centered over the background, whatever the window's shape.
    [Test]
    public async Task TheLoadingPicture_IsFitted_InATallWindow()
    {
        await AssertPictureFitted(32, 32, 0, 8, 32, 24);
    }

    [Test]
    public async Task TheLoadingPicture_IsFitted_InAWideWindow()
    {
        await AssertPictureFitted(64, 16, 16, 0, 48, 16);
    }

    private static async Task AssertPictureFitted(uint width, uint height, int left, int top, int right, int bottom)
    {
        Image<Rgba8> source = Picture();
        Rig rig = Compose(settings =>
        {
            settings.Width = width;
            settings.Height = height;
            settings.LoadingPicture = () => source;
            settings.LoadingBackground = Color.Linear(0f, 1f, 0f, 1f);
        });
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Image<Rgba8> image = await Loading(rig, scope);
        Rgba8 green = new Rgba8(0, 255, 0, 255);
        // Linear blue at alpha 128/255 over green; the encode may round either way.
        byte half = image.PixelGet((uint)right - 1, (uint)top).B;
        Assert.That(half, Is.InRange(187, 189));
        int middle = (left + right) / 2;
        for (int y = 0; y < height; ++y)
        {
            for (int x = 0; x < width; ++x)
            {
                if (Math.Abs(x - middle) <= 1)
                {
                    // Filtered between the halves.
                    continue;
                }
                bool inside = x >= left && x < right && y >= top && y < bottom;
                Rgba8 pixel = image.PixelGet((uint)x, (uint)y);
                if (!inside)
                {
                    Assert.That(pixel, Is.EqualTo(green), $"({x}, {y})");
                }
                else if (x < middle)
                {
                    Assert.That(pixel, Is.EqualTo(new Rgba8(255, 0, 0, 255)), $"({x}, {y})");
                }
                else
                {
                    Assert.That((pixel.R, pixel.B), Is.EqualTo(((byte)0, half)), $"({x}, {y})");
                    Assert.That(pixel.G, Is.InRange(186, 189), $"({x}, {y})");
                }
            }
        }
        Assert.That(source.Pixels[63], Is.EqualTo(new Rgba8(0, 0, 255, 128)), "the game's image is left as it was");
    }

    // A tiling window manager sizes a new window as soon as it's shown, and a phone turns.
    [Test]
    public async Task AResizeWhileLoading_ShowsTheLoadingFrameAgain_BeforeTheLoadAndDuringIt()
    {
        Rig rig = Compose(settings => settings.LoadingBackground = Color.Linear(0f, 1f, 0f, 1f));
        bool? shown = null;
        ModuleGame game = new ModuleGame { OnStart = () => shown ??= rig.Platform.HasPresentedLoading(rig.Stage.Window!), StepsLeft = int.MaxValue };
        using EngineScope scope = new EngineScope(modules: rig.Modules.Append(game).ToArray());
        await Loading(rig, scope);
        Window window = rig.Stage.Window!;
        Assert.That(shown, Is.Null);
        rig.Harness.PushResized(window, 20, 10);
        scope.IterateWithElapsed(0);
        Assert.That(shown, Is.Null, "the resize took the shown frame, and the next is up only once this iterate returns");
        scope.IterateWithElapsed(0);
        Assert.That(shown, Is.True);
        rig.Harness.PushResized(window, 10, 20);
        scope.IterateWithElapsed(0);
        scope.IterateWithElapsed(0);
        Image<Rgba8> image = await rig.Platform.Capture(window);
        Assert.That((image.Width, image.Height), Is.EqualTo((10u, 20u)));
        Assert.That(image.Pixels.ToArray().Distinct(), Is.EqualTo(new[] { new Rgba8(0, 255, 0, 255) }));
        // A phone's window gone and back, with the app never told of a new size.
        rig.Platform.ReleaseNativeWindow(window);
        scope.IterateWithElapsed(0);
        rig.Platform.ReturnNativeWindow(window);
        scope.IterateWithElapsed(0);
        Assert.That(rig.Platform.HasPresentedLoading(window), Is.True);
        game.StepsLeft = 0;
        await Presented(rig, scope);
    }

    private sealed class ClockFake : TimeProvider
    {
        public TimeSpan Now { get; set; }

        public override long TimestampFrequency
        {
            get { return TimeSpan.TicksPerSecond; }
        }

        public override long GetTimestamp()
        {
            return Now.Ticks;
        }
    }

    // The GPU never answers within two iterates, so the clock alone makes it slow.
    [Test]
    public void AGpuThatDoesntAnswer_IsWarnedOfOnce()
    {
        Rig rig = Compose();
        ClockFake clock = new ClockFake();
        rig.Stage.Time = clock;
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        Assert.That(rig.Stage.Context!.Status, Is.EqualTo(RenderInitStatus.Pending));
        clock.Now = TimeSpan.FromSeconds(11);
        scope.Expect(LogLevel.Warn, record => record.File.EndsWith("ModuleStage.cs", StringComparison.Ordinal));
        scope.IterateWithElapsed(0);
        clock.Now = TimeSpan.FromSeconds(22);
        scope.IterateWithElapsed(0);
    }

    // A player who leaves the app as it starts and comes back later waited for nothing.
    [Test]
    public void TimeInTheBackground_IsntTheGpus()
    {
        Rig rig = Compose();
        ClockFake clock = new ClockFake();
        rig.Stage.Time = clock;
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        rig.Harness.PushLifecycle(LifecycleEvent.Suspended);
        scope.IterateWithElapsed(0);
        clock.Now = TimeSpan.FromSeconds(11);
        rig.Harness.PushLifecycle(LifecycleEvent.Resumed);
        scope.IterateWithElapsed(0);
        Assert.That(Engine.IsSuspended, Is.False);
    }

    // The window never settles, so the load goes ahead rather than wait for ever.
    [Test]
    public async Task AWindowResizedEveryFrame_StillGetsItsLoad()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        await Loading(rig, scope);
        Stopwatch clock = Stopwatch.StartNew();
        for (uint i = 0; !Engine.IsReady; ++i)
        {
            rig.Harness.PushResized(rig.Stage.Window!, 20 + i % 2, 10);
            scope.IterateWithElapsed(0);
            Assert.That(clock.Elapsed, Is.LessThan(bound), "the stage never started");
        }
    }

    [Test]
    public async Task ALoadingPictureThatThrows_StopsTheEngine()
    {
        Rig rig = Compose(settings => settings.LoadingPicture = () => throw new InvalidOperationException("no such picture"));
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        InvalidOperationException? thrown = null;
        Stopwatch clock = Stopwatch.StartNew();
        while (thrown == null)
        {
            Assert.That(clock.Elapsed, Is.LessThan(bound), "the picture was never asked for");
            await TestTurn.Next();
            try
            {
                scope.IterateWithElapsed(0);
            }
            catch (InvalidOperationException exception)
            {
                thrown = exception;
            }
        }
        Assert.That(thrown.Message, Is.EqualTo("no such picture"));
        Assert.Throws<InvalidOperationException>(() => scope.IterateWithElapsed(0));
    }

    // The window's own events reach whoever subscribed, unlike the trees' input: the game may act on them while it loads.
    [Test]
    public async Task AWindowsOwnEvents_ArriveWhileLoading()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        int wheels = 0;
        rig.Stage.Window!.MouseWheel += (_, _) => ++wheels;
        rig.Harness.PushMouseWheel(rig.Stage.Window!, new MouseWheelEventData(new Vector2F(0, 2), new Vector2F(7, 8), KeyModifiers.None));
        scope.IterateWithElapsed(0);
        Assert.That((wheels, Engine.IsReady), Is.EqualTo((1, false)));
        await Started(scope);
    }

    [Test]
    public async Task NoLoadingPicture_ShowsBlack()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Image<Rgba8> image = await Loading(rig, scope);
        Assert.That(image.Pixels.ToArray().Distinct(), Is.EqualTo(new[] { new Rgba8(0, 0, 0, 255) }));
    }

    // The picture's decoding may be slow, and some platforms show the window only when the host's frame returns.
    [Test]
    public async Task TheLoadingPicture_IsAskedForOnce_AfterTheIterateThatOpensTheWindow()
    {
        List<(bool Window, int Iterates)> asked = new List<(bool, int)>();
        int iterates = 0;
        Rig? rig = null;
        rig = Compose(settings => settings.LoadingPicture = () =>
        {
            asked.Add((rig!.Stage.Window != null, iterates));
            return Picture();
        });
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        while (!Engine.IsReady)
        {
            scope.IterateWithElapsed(0);
            iterates += 1;
            Assert.That(iterates, Is.LessThan(100000), "the stage never started");
            await TestTurn.Next();
        }
        Assert.That(asked.Count, Is.EqualTo(1));
        Assert.That(asked[0].Window, Is.True);
        Assert.That(asked[0].Iterates, Is.GreaterThan(0));
    }

    // A window started minimized, which has no size.
    [Test]
    public async Task AWindowThatShowsNothing_HoldsTheLoadBriefly()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        rig.Harness.PushResized(rig.Stage.Window!, 0, 0);
        await Started(scope);
        Assert.That(rig.Platform.HasPresentedLoading(rig.Stage.Window!), Is.False);
        rig.Harness.PushResized(rig.Stage.Window!, 32, 16);
        await Presented(rig, scope);
    }

    // A minimized window opened again in time; a threaded web build's first frames are late too, since its canvas arrives a turn after its window.
    [Test]
    public async Task AWindowThatShowsItsFirstFramesLate_StillShowsTheLoadingFrame()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        scope.IterateWithElapsed(0);
        rig.Harness.PushResized(rig.Stage.Window!, 0, 0);
        Stopwatch clock = Stopwatch.StartNew();
        while (rig.Stage.Context!.Status == RenderInitStatus.Pending)
        {
            scope.IterateWithElapsed(0);
            Assert.That(clock.Elapsed, Is.LessThan(bound), "the GPU never started");
            await TestTurn.Next();
        }
        rig.Harness.PushResized(rig.Stage.Window!, 32, 16);
        await Loading(rig, scope);
    }

    [Test]
    public void ClosedBeforeTheGameLoads_ItNeverDoes()
    {
        Rig rig = Compose();
        ModuleGame game = new ModuleGame { OnStart = () => Assert.Fail("a closed game loaded") };
        using EngineScope scope = new EngineScope(modules: rig.Modules.Append(game).ToArray());
        scope.IterateWithElapsed(0);
        rig.Harness.PushCloseRequested(rig.Stage.Window!);
        scope.IterateWithElapsed(0);
        Assert.That((Engine.ExitQueued, Engine.IsReady), Is.EqualTo((true, false)));
        scope.IterateWithElapsed(0);
    }

    // Clicks on the loading picture are not the game's, however late in the load they come; what is still held is.
    [Test]
    public async Task InputWhileLoading_LeavesOnlyWhatIsHeld()
    {
        Rig rig = Compose();
        KeyWatcher watcher = new KeyWatcher();
        rig.Stage.Scene.Add(watcher, 0);
        ModuleGame game = new ModuleGame { OnStart = () => rig.Harness.PushKey(rig.Stage.Window!, new KeyEventData(KeyCode.Space, default, true, false, false, KeyModifiers.None)) };
        using EngineScope scope = new EngineScope(modules: rig.Modules.Append(game).ToArray());
        scope.IterateWithElapsed(0);
        rig.Harness.PushMouseWheel(rig.Stage.Window!, new MouseWheelEventData(new Vector2F(0, 2), new Vector2F(7, 8), KeyModifiers.None));
        await Started(scope);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(watcher.Seen, Is.EqualTo(new[] { "pressed=False held=True" }));
        Assert.That(watcher.Mouse[0], Does.Contain("wheel=(0, 0)"));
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
    public async Task TheTrees_ReadTheMainWindowsInput()
    {
        Rig rig = Compose();
        KeyWatcher watcher = new KeyWatcher();
        rig.Stage.Scene.Add(watcher, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        await Started(scope);
        rig.Harness.PushKey(rig.Stage.Window!, new KeyEventData(KeyCode.Space, default, true, false, false, KeyModifiers.None));
        scope.IterateWithElapsed(MainLoop.FixedStep);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(watcher.Seen, Is.EqualTo(new[] { "pressed=True held=True", "pressed=False held=True" }));
    }

    // The mouse, and the view following the window's size.
    [Test]
    public async Task TheTrees_ReadTheMainWindowsMouseAndView()
    {
        Rig rig = Compose();
        KeyWatcher watcher = new KeyWatcher();
        rig.Stage.Scene.Add(watcher, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        await Started(scope);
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
    public async Task ATreeReadingTheWindowLive_IsRefused()
    {
        Rig rig = Compose();
        KeyWatcher watcher = new KeyWatcher { Live = rig.Stage };
        rig.Stage.Scene.Add(watcher, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        await Started(scope);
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
