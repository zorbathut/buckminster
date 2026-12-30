using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Buckminster.Os;
using Buckminster.Rhl;
using Buckminster.Rll;
using Buckminster.Scene;
using Buckminster.Stage;
using NUnit.Framework;

namespace Buckminster.Tests.SceneRenderT;

// A 2D tree drawn into the stage's frame on the offscreen rendering platform: the viewport fill, flat rects and tinted sprites land on exact pixels, clipped to the viewport, with the margins left black.
[TestFixture]
[RequiresGpu]
public class SceneLayer2DTests
{
    private static readonly TimeSpan bound = TimeSpan.FromSeconds(60);
    private static readonly Rgba8 Black = new Rgba8(0, 0, 0, 255);
    private static readonly Rgba8 Green = new Rgba8(0, 255, 0, 255);
    private static readonly Rgba8 Red = new Rgba8(255, 0, 0, 255);
    private static readonly Rgba8 Blue = new Rgba8(0, 0, 255, 255);

    private sealed class Rig
    {
        public required WindowingHarness Harness { get; init; }
        public required ModulePlatformFakeRendering Platform { get; init; }
        public required ModuleStage Stage { get; init; }
        public required IModule[] Modules { get; init; }
    }

    // A 70x40 window: a 32x20 design kept whole at scale 2 shows as 64x40 with 3-pixel margins at the sides.
    private static Rig Compose()
    {
        ModulePlatformFakeRendering platform = new ModulePlatformFakeRendering();
        WindowingHarness harness = new WindowingHarness(platform);
        ModuleStage stage = new ModuleStage();
        stage.Settings.Title = "scene layer test";
        stage.Settings.Width = 70;
        stage.Settings.Height = 40;
        stage.Settings.Unit = WindowSizeUnit.Physical;
        return new Rig { Harness = harness, Platform = platform, Stage = stage, Modules = harness.Modules.Append(stage).ToArray() };
    }

    private static Camera2D Camera()
    {
        return new Camera2D { Position = new Vector2F(16, 10), Fit = new FitPolicy(new Vector2F(32, 20), FitAspect.Keep, FitScale.Whole) };
    }

    private static Image<Rgba8> WhiteImage(uint size)
    {
        Image<Rgba8> image = new Image<Rgba8>(size, size);
        image.Pixels.Fill(new Rgba8(255, 255, 255, 255));
        return image;
    }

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

    private static Rgba8 At(Image<Rgba8> image, uint x, uint y)
    {
        return image.PixelGet(x, y);
    }

    [Test]
    public async Task ATree_DrawsIntoItsViewport_ClippedThere_WithTheMarginsBlack()
    {
        Rig rig = Compose();
        Node2D root = new Node2D();
        root.Add(Slot.Children, Camera());
        root.Add(Slot.Children, new ColorRect { Size = new Vector2F(4, 4), Color = Color.Linear(1f, 0f, 0f, 1f) });
        Sprite2D inside = new Sprite2D { Image = "white", Centered = false, Position = new Vector2F(20, 10), Modulate = Color.Linear(0f, 0f, 1f, 1f) };
        // Past the viewport's right edge: device 65..69, clipped at 67.
        Sprite2D past = new Sprite2D { Image = "white", Centered = false, Position = new Vector2F(31, 0), Modulate = Color.Linear(0f, 0f, 1f, 1f) };
        root.Add(Slot.Children, inside);
        root.Add(Slot.Children, past);
        TreeId tree = rig.Stage.Scene.Add(root, 0);
        // The scope first, so the layer and images it draws with are released before the stage's renderer, as a game module's shutdown does.
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        using SceneImages images = new SceneImages();
        images.Add("white", WhiteImage(2));
        using SceneLayer2D layer = new SceneLayer2D(rig.Stage, tree, images, new SceneLayer2DSettings(Color.Linear(0f, 1f, 0f, 1f), true, RenderFilterMode.Nearest));
        rig.Stage.AddLayer(layer, 0);
        Window window = await Presented(rig, scope);
        Image<Rgba8> image = await rig.Platform.Capture(window);
        Assert.That((At(image, 2, 20), At(image, 67, 20), At(image, 69, 0)), Is.EqualTo((Black, Black, Black)), "the margins");
        Assert.That((At(image, 3, 0), At(image, 10, 7), At(image, 11, 8)), Is.EqualTo((Red, Red, Green)), "the rect covers device (3, 0) to (11, 8)");
        Assert.That((At(image, 43, 20), At(image, 46, 23), At(image, 47, 24)), Is.EqualTo((Blue, Blue, Green)), "the sprite covers device (43, 20) to (47, 24)");
        Assert.That((At(image, 65, 0), At(image, 66, 3), At(image, 67, 0)), Is.EqualTo((Blue, Blue, Black)), "the sprite past the edge, clipped");
        rig.Stage.RemoveLayer(layer);
    }

    // An image lands the right way up, texel for texel under nearest filtering, its half-transparent texel premultiplied and blended over the fill: red, green / blue, half white, each texel 2x2 device pixels at scale 2.
    [Test]
    public async Task AnImage_LandsTheRightWayUp_PremultipliedOverTheFill()
    {
        Rig rig = Compose();
        Node2D root = new Node2D();
        root.Add(Slot.Children, Camera());
        root.Add(Slot.Children, new Sprite2D { Image = "quad", Centered = false, Position = new Vector2F(10, 5) });
        TreeId tree = rig.Stage.Scene.Add(root, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        using SceneImages images = new SceneImages();
        Image<Rgba8> quad = new Image<Rgba8>(2, 2);
        quad.PixelSet(0, 0, new Rgba8(255, 0, 0, 255));
        quad.PixelSet(1, 0, new Rgba8(0, 255, 0, 255));
        quad.PixelSet(0, 1, new Rgba8(0, 0, 255, 255));
        quad.PixelSet(1, 1, new Rgba8(255, 255, 255, 128));
        images.Add("quad", quad);
        // The registry took a copy: changing the caller's image after Add changes nothing drawn.
        quad.PixelSet(0, 0, new Rgba8(0, 0, 0, 255));
        using SceneLayer2D layer = new SceneLayer2D(rig.Stage, tree, images, new SceneLayer2DSettings(Color.Linear(0f, 0f, 0f, 1f), true, RenderFilterMode.Nearest));
        rig.Stage.AddLayer(layer, 0);
        Window window = await Presented(rig, scope);
        Image<Rgba8> image = await rig.Platform.Capture(window);
        // The sprite's (0, 0) is device (3 + 20, 10).
        Assert.That((At(image, 23, 10), At(image, 24, 11)), Is.EqualTo((Red, Red)));
        Assert.That((At(image, 25, 10), At(image, 26, 11)), Is.EqualTo((Green, Green)));
        Assert.That(At(image, 23, 12), Is.EqualTo(Blue));
        // Half white over black: linear 0.5 (128 straight alpha is 0.502), stored sRGB-encoded as 188.
        Rgba8 half = At(image, 25, 12);
        Assert.That(new[] { half.R, half.G, half.B }, Is.All.InRange(187, 189), $"half white over black is {half}");
        rig.Stage.RemoveLayer(layer);
    }

    // What a layer and its images make is listed under their names, against the game's lines, and goes with them.
    [Test]
    public async Task DisposedLayerAndImages_LeaveNothingLoaded()
    {
        Rig rig = Compose();
        Node2D root = new Node2D();
        root.Add(Slot.Children, Camera());
        root.Add(Slot.Children, new Sprite2D { Image = "white" });
        TreeId tree = rig.Stage.Scene.Add(root, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        for (int i = 0; i < 3; ++i)
        {
            using SceneImages images = new SceneImages();
            images.Add("white", WhiteImage(2));
            using SceneLayer2D layer = new SceneLayer2D(rig.Stage, tree, images, new SceneLayer2DSettings(Color.Linear(0f, 0f, 0f, 1f), true, RenderFilterMode.Nearest));
            rig.Stage.AddLayer(layer, 0);
            await Presented(rig, scope);
            LoadedItem[] made = rig.Stage.Renderer.Loaded().Items.Where(item => item.Type != typeof(ShaderSet)).ToArray();
            Assert.That(made.Select(item => item.Owner), Is.SupersetOf(new[] { nameof(SceneImages), nameof(SceneLayer2D) }).And.All.Not.Null);
            Assert.That(made.Select(item => System.IO.Path.GetFileName(item.File)), Is.All.EqualTo("SceneLayer2DTests.cs"));
            Assert.That(made.Single(item => item.Owner == nameof(SceneImages)).Name, Is.EqualTo("white"));
            rig.Stage.RemoveLayer(layer);
        }
        Assert.That(rig.Stage.Renderer.Loaded().Items.Select(item => item.Type), Is.EqualTo(new[] { typeof(ShaderSet) }));
    }

    // A layer with no fill draws over the one beneath, so a second tree stacks over the first.
    [Test]
    public async Task TwoLayers_Stack_TheSecondWithNoFill()
    {
        Rig rig = Compose();
        Node2D world = new Node2D();
        world.Add(Slot.Children, Camera());
        world.Add(Slot.Children, new ColorRect { Size = new Vector2F(4, 4), Color = Color.Linear(1f, 0f, 0f, 1f) });
        Node2D hud = new Node2D();
        hud.Add(Slot.Children, Camera());
        hud.Add(Slot.Children, new ColorRect { Position = new Vector2F(10, 0), Size = new Vector2F(4, 4), Color = Color.Linear(0f, 0f, 1f, 1f) });
        TreeId worldId = rig.Stage.Scene.Add(world, 0);
        TreeId hudId = rig.Stage.Scene.Add(hud, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        using SceneImages images = new SceneImages();
        using SceneLayer2D bottom = new SceneLayer2D(rig.Stage, worldId, images, new SceneLayer2DSettings(Color.Linear(0f, 1f, 0f, 1f), true, RenderFilterMode.Nearest));
        using SceneLayer2D top = new SceneLayer2D(rig.Stage, hudId, images, new SceneLayer2DSettings(null, true, RenderFilterMode.Nearest));
        rig.Stage.AddLayer(bottom, 0);
        rig.Stage.AddLayer(top, 1);
        Window window = await Presented(rig, scope);
        Image<Rgba8> image = await rig.Platform.Capture(window);
        Assert.That((At(image, 4, 4), At(image, 24, 4), At(image, 40, 30)), Is.EqualTo((Red, Blue, Green)));
        rig.Stage.RemoveLayer(top);
        rig.Stage.RemoveLayer(bottom);
    }

    [Test]
    public async Task ALayerForATreeTheStageDoesntHold_Throws()
    {
        Rig rig = Compose();
        using SceneImages images = new SceneImages();
        using SceneLayer2D layer = new SceneLayer2D(rig.Stage, new TreeId(99), images, new SceneLayer2DSettings(null, false, RenderFilterMode.Nearest));
        rig.Stage.AddLayer(layer, 0);
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        // The refused frame is abandoned unpresented, which the surface reports when the stage releases it.
        scope.Expect(LogLevel.Error, record => record.File.EndsWith("/surface.rs", StringComparison.Ordinal));
        Stopwatch clock = Stopwatch.StartNew();
        InvalidOperationException? refused = null;
        while (refused == null)
        {
            try
            {
                scope.IterateWithElapsed(0);
            }
            catch (InvalidOperationException exception)
            {
                refused = exception;
            }
            Assert.That(clock.Elapsed, Is.LessThan(bound), "the layer never drew");
            await TestTurn.Next();
        }
        Assert.That(refused.Message, Does.Contain("no tree"));
    }
}
