using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Scene;
using Buckminster.Stage;
using Buckminster.Usergame.Pong;
using NUnit.Framework;

[assembly: Buckminster.Tests.EngineScopeAfterEachTest]

namespace Buckminster.Tests;

// The game as the host composes it, in-process, drawing offscreen through the rendering fake platform. Frames are taken with time frozen (zero steps), so the scene stays as it starts.
[TestFixture]
[RequiresGpu]
public class UsergamePongTests
{
    private static readonly TimeSpan bound = TimeSpan.FromSeconds(60);
    private static readonly Rgba8 ViewportFill = new Rgba8(27, 27, 32, 255);
    private static readonly Rgba8 Background = new Rgba8(36, 39, 42, 255);
    private static readonly Rgba8 Cyan = new Rgba8(0, 255, 255, 255);
    private static readonly Rgba8 Magenta = new Rgba8(255, 0, 255, 255);
    private static readonly Rgba8 White = new Rgba8(255, 255, 255, 255);
    private static readonly Rgba8 Black = new Rgba8(0, 0, 0, 255);

    private sealed class Rig
    {
        public required WindowingHarness Harness { get; init; }
        public required ModulePlatformFakeRendering Platform { get; init; }
        public required ModuleStage Stage { get; init; }
        public required IModule[] Modules { get; init; }
    }

    private static Rig Compose()
    {
        ModulePlatformFakeRendering platform = new ModulePlatformFakeRendering { DisplayScale = 1f };
        WindowingHarness harness = new WindowingHarness(platform);
        // The project lists the stage, whose module the host boots between its own and the game's.
        ModuleStage stage = new ModuleStage();
        IModule[] packageModules = { stage };
        return new Rig { Harness = harness, Platform = platform, Stage = stage, Modules = UsergameBoot.BootList(new UsergamePong(), harness.Modules, packageModules) };
    }

    // Iterates with time frozen until the stage has presented a frame since the window last changed size, then captures it.
    private static async Task<Image<Rgba8>> Frame(Rig rig, EngineScope scope)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            scope.IterateWithElapsed(0);
            Window? window = rig.Stage.Window;
            if (window != null && rig.Platform.HasPresented(window))
            {
                return await rig.Platform.Capture(window);
            }
            Assert.That(clock.Elapsed, Is.LessThan(bound), "pong never presented a frame");
            await TestTurn.Next();
        }
    }

    private static Rgba8 At(Image<Rgba8> image, int x, int y)
    {
        return image.Pixels[(int)(y * image.Width + x)];
    }

    private static Paddle Left(Rig rig)
    {
        return rig.Stage.Scene.Trees.Single().Root!.Children(Slot.Children).OfType<Paddle>().Single(paddle => paddle.Name == "Left");
    }

    // The game is its usergame and its scene: the stage ticks the tree, so there's no module of the game's own.
    [Test]
    public void TheGame_ComposesNoModules()
    {
        Assert.That(new UsergamePong().Compose(new UsergameContext("test", new WindowingHarness().Modules, new IModule[] { new ModuleStage() })), Is.Empty);
    }

    [Test]
    public async Task AKeyHeldInTheWindow_MovesItsPaddle()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        await Frame(rig, scope);
        rig.Harness.PushKey(rig.Stage.Window!, new KeyEventData(KeyCode.KeyS, default, true, false, false, KeyModifiers.None));
        for (int tick = 0; tick < 30; tick++)
        {
            scope.IterateWithElapsed(1.0 / 60);
        }
        Assert.That(Left(rig).Position.Y, Is.GreaterThan(PongScene.LeftStart.Y + 40f));
    }

    // At the design size the fixed pieces land where Godot's own screenshot of the demo (2d/pong/screenshots/pong.png, 640x400) has them: the dashed separator in columns 319 and 320, the left paddle's sprite in columns 64 to 71 and the right's in 560 to 567, each snapped from its fractional start. The ball, which the screenshot shows mid-rally, is checked at its start against the same snap.
    [Test]
    public async Task AtTheDesignSize_ThePiecesLandWhereGodotDrawsThem()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Image<Rgba8> frame = await Frame(rig, scope);
        Assert.That((frame.Width, frame.Height), Is.EqualTo((640u, 400u)));
        // Godot's separator: two white pixels across, in dashes two rows long starting at row 2, except where the ball sits over it at the start.
        int[] ballRows = Enumerable.Range(187, 8).ToArray();
        for (int y = 0; y < 400; y++)
        {
            if (ballRows.Contains(y))
            {
                continue;
            }
            Rgba8 expected = y % 4 >= 2 ? White : Background;
            Assert.That((At(frame, 319, y), At(frame, 320, y)), Is.EqualTo((expected, expected)), $"separator row {y}");
        }
        // The ball, snapped from (320.5, 191.124) to (321, 191): its 8x8 sprite from column 317 and row 187 (a rounded square, full across its middle rows and columns).
        Assert.That(Enumerable.Range(0, 640).Where(x => At(frame, x, 190) == White), Is.EqualTo(Enumerable.Range(317, 8)));
        Assert.That(Enumerable.Range(0, 400).Where(y => At(frame, 322, y) == White), Is.EqualTo(ballRows));
        Assert.That(At(frame, 318, 2), Is.EqualTo(Background));
        Assert.That(At(frame, 321, 2), Is.EqualTo(Background));
        // The paddles: rows 177 to 208 (left) and 173 to 204 (right), snapped from 192.594 and 188.919.
        int[] leftColumns = Enumerable.Range(0, 640).Where(x => At(frame, x, 192) == Cyan).ToArray();
        int[] rightColumns = Enumerable.Range(0, 640).Where(x => At(frame, x, 189) == Magenta).ToArray();
        Assert.That(leftColumns, Is.EqualTo(Enumerable.Range(64, 8)));
        Assert.That(rightColumns, Is.EqualTo(Enumerable.Range(560, 8)));
        int[] leftRows = Enumerable.Range(0, 400).Where(y => At(frame, 67, y) == Cyan).ToArray();
        Assert.That(leftRows, Is.EqualTo(Enumerable.Range(177, 32)));
        Assert.That(At(frame, 600, 20), Is.EqualTo(Background));
    }

    // A larger window of another shape: the canvas scales by whole steps and expands, so the viewport's fill shows beyond the field and the stage's black beyond the viewport.
    [Test]
    public async Task ALargerWindow_ScalesByWholeStepsAndExpands()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        await Frame(rig, scope);
        // Scale 2, the viewport 650x450 canvas pixels: 1300x900 device pixels, one column and row of margin.
        rig.Harness.PushResized(rig.Stage.Window!, 1301, 901);
        Image<Rgba8> frame = await Frame(rig, scope);
        Assert.That((frame.Width, frame.Height), Is.EqualTo((1301u, 901u)));
        // The field is centred in the viewport: 5 canvas pixels in from the left, 25 down from the top.
        Assert.That(At(frame, 200, 10), Is.EqualTo(ViewportFill));
        Assert.That(At(frame, 200, 60), Is.EqualTo(Background));
        Assert.That(At(frame, 145, 2 * (25 + 192)), Is.EqualTo(Cyan));
        Assert.That(At(frame, 2 * (5 + 563), 2 * (25 + 189)), Is.EqualTo(Magenta));
        Assert.That(At(frame, 1300, 450), Is.EqualTo(Black));
        Assert.That(At(frame, 650, 900), Is.EqualTo(Black));
    }
}
