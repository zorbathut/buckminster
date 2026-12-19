using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Stage;
using Buckminster.Usergame.Raymarch;
using NUnit.Framework;

namespace Buckminster.Tests;

// The raymarch demo in-process, its own render code drawing offscreen through the rendering fake platform. Game time stands still throughout (every iterate has a zero step, and the loop renders anyway), so each frame is a pure function of the demo's state; the window is tiny, which keeps lavapipe quick.
[TestFixture]
[RequiresGpu]
public class UsergameRaymarchTests
{
    // The demo's 960x540 logical window comes out 64x36 device pixels.
    private const float DisplayScale = 1f / 15f;
    private static readonly TimeSpan bound = TimeSpan.FromSeconds(60);

    private sealed class Rig
    {
        public required WindowingHarness Harness { get; init; }
        public required ModulePlatformFakeRendering Platform { get; init; }
        public required IModule[] Modules { get; init; }
    }

    private static Rig Compose()
    {
        ModulePlatformFakeRendering platform = new ModulePlatformFakeRendering { DisplayScale = DisplayScale };
        WindowingHarness harness = new WindowingHarness(platform);
        // The project lists the stage, whose module the host boots between its own and the game's.
        IModule[] packageModules = { new ModuleStage() };
        List<IModule> modules = new List<IModule>(harness.Modules);
        modules.AddRange(packageModules);
        modules.AddRange(new UsergameRaymarch().Compose(new UsergameContext("test", harness.Modules, packageModules)));
        return new Rig { Harness = harness, Platform = platform, Modules = modules.ToArray() };
    }

    // Iterates with time frozen until the demo has presented a frame to its window, which takes as many iterates as its render device takes to get ready.
    private static async Task<Window> FirstFrame(Rig rig, EngineScope scope)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            scope.IterateWithElapsed(0);
            Window? window = rig.Harness.Windows.SingleOrDefault();
            if (window != null && rig.Platform.HasPresented(window))
            {
                return window;
            }
            Assert.That(clock.Elapsed, Is.LessThan(bound), "the demo never presented a frame");
            await TestTurn.Next();
        }
    }

    // One more frame with time still frozen, showing whatever the last events changed.
    private static async Task<Image<Rgba8>> NextFrame(Rig rig, EngineScope scope, Window window)
    {
        scope.IterateWithElapsed(0);
        return await rig.Platform.Capture(window);
    }

    private static void PushKey(Rig rig, Window window, KeyCode code, bool pressed)
    {
        rig.Harness.PushKey(window, new KeyEventData(code, default, pressed, repeat: false, cancelled: false, KeyModifiers.None));
    }

    private static Rgba8 At(Image<Rgba8> image, uint x, uint y)
    {
        return image.Pixels[(int)(y * image.Width + x)];
    }

    [Test]
    public async Task FramesAreAFunctionOfState()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Window window = await FirstFrame(rig, scope);
        Image<Rgba8> first = await rig.Platform.Capture(window);
        Image<Rgba8> second = await NextFrame(rig, scope, window);
        Assert.That((first.Width, first.Height), Is.EqualTo((64u, 36u)));
        Assert.That(second.Pixels.ToArray(), Is.EqualTo(first.Pixels.ToArray()));
        // Something is drawn: not one flat colour.
        Assert.That(first.Pixels.ToArray().Distinct().Count(), Is.GreaterThan(1));
    }

    [Test]
    public async Task Space_ChangesTheScene()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Window window = await FirstFrame(rig, scope);
        Image<Rgba8> before = await rig.Platform.Capture(window);
        PushKey(rig, window, KeyCode.Space, pressed: true);
        PushKey(rig, window, KeyCode.Space, pressed: false);
        Image<Rgba8> after = await NextFrame(rig, scope, window);
        Assert.That(after.Pixels.ToArray(), Is.Not.EqualTo(before.Pixels.ToArray()));
    }

    // A click sends a pulse across the floor from where it lands: the C# side projects the click onto the floor (ModuleRaymarch.Pulse) and the shader draws the wave around that point with its own camera, so the two must agree for the wave to show under the click.
    [Test]
    public async Task Click_PulsesTheFloorUnderIt()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Window window = await FirstFrame(rig, scope);
        Image<Rgba8> before = await rig.Platform.Capture(window);
        // Low in the frame, off to the side of the scene's centrepiece: floor.
        const uint clickX = 12;
        const uint clickY = 31;
        Vector2F at = new Vector2F(clickX, clickY);
        rig.Harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: true, cancelled: false, at, KeyModifiers.None));
        rig.Harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: false, cancelled: false, at, KeyModifiers.None));
        Image<Rgba8> after = await NextFrame(rig, scope, window);
        Assert.That(At(after, clickX, clickY), Is.Not.EqualTo(At(before, clickX, clickY)), "the floor under the click didn't change");
        // The sky is far from any floor the wave reaches.
        for (uint x = 0; x < after.Width; x++)
        {
            Assert.That(At(after, x, 0), Is.EqualTo(At(before, x, 0)), $"sky pixel ({x}, 0) changed");
        }
    }

    [Test]
    public async Task EscapeQuits()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Window window = await FirstFrame(rig, scope);
        PushKey(rig, window, KeyCode.Escape, pressed: true);
        scope.IterateWithElapsed(0);
        Assert.That(Engine.ExitQueued, Is.True);
        Assert.That(window.IsDestroyed, Is.True);
    }

    [Test]
    public async Task CloseQuits()
    {
        Rig rig = Compose();
        using EngineScope scope = new EngineScope(modules: rig.Modules);
        Window window = await FirstFrame(rig, scope);
        rig.Harness.PushCloseRequested(window);
        scope.IterateWithElapsed(0);
        Assert.That(Engine.ExitQueued, Is.True);
        Assert.That(window.IsDestroyed, Is.True);
    }
}
