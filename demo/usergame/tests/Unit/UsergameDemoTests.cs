using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Host;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Stage;
using Buckminster.Usergame.Demo;
using NUnit.Framework;

namespace Buckminster.Tests;

// The demo usergame end to end, in-process, through EngineScope's deterministic IterateWithElapsed instead of the wall clock.
[TestFixture]
public class UsergameDemoTests
{
    // A headless run as the desktop host boots it: the headless platform, the project's package modules, then the game's.
    [Test]
    public void Headless_RunsToExactlyOneHundredTicks()
    {
        HostHeadlessPlatform platform = new HostHeadlessPlatform();
        IModule[] packageModules = { new ModuleGamepad(), new ModuleStage() };
        IEnumerable<IModule> usergame = new UsergameDemo().Compose(new UsergameContext("test", platform.Modules, packageModules));
        using EngineScope scope = new EngineScope(modules: platform.Modules.Concat(packageModules).Concat(usergame).ToArray());
        // One fixed step per iterate: the first latches Ready (no ticks), each later one runs exactly one. The runaway bound sits well above 100 so "never exited" reads as its own failure, not an off-by-one.
        int iterates = 0;
        while (!Engine.ExitQueued && iterates < 1000)
        {
            scope.IterateWithElapsed(MainLoop.FixedStep);
            iterates += 1;
        }
        Assert.That(Engine.ExitQueued, Is.True, $"ExitQueued never set after {Engine.TickCount} ticks");
        Assert.That(Engine.TickCount, Is.EqualTo(100));
    }

    // The host's half faked by the shared harness, its windows rendering offscreen, so the usergame finds the stage and composes its windowed half; events reach the demo the way live ones do.
    private static (WindowingHarness Harness, ModuleStage Stage, IModule[] Modules) WindowedComposition()
    {
        WindowingHarness harness = new WindowingHarness(new ModulePlatformFakeRendering());
        // The project lists the stage and gamepad packages, whose modules the host boots between its own and the game's.
        IModule[] packageModules = { new ModuleGamepad(), new ModuleStage() };
        IEnumerable<IModule> usergame = new UsergameDemo().Compose(new UsergameContext("test", harness.Modules, packageModules));
        return (harness, packageModules.OfType<ModuleStage>().Single(), harness.Modules.Concat(packageModules).Concat(usergame).ToArray());
    }

    [Test]
    [RequiresGpu]
    public void EscapeQuitsTheWindowedDemo()
    {
        (WindowingHarness harness, ModuleStage stage, IModule[] modules) = WindowedComposition();
        using EngineScope scope = new EngineScope(modules: modules);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Window window = stage.Window!;
        Assert.That(Engine.ExitQueued, Is.False);

        harness.PushKey(window, new KeyEventData(KeyCode.Escape, default, pressed: true, repeat: false, cancelled: false, KeyModifiers.None));
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(Engine.ExitQueued, Is.True);
        Assert.That(window.IsDestroyed, Is.True);
    }

    [Test]
    [RequiresGpu]
    public void CloseButtonQuitsTheWindowedDemo()
    {
        (WindowingHarness harness, ModuleStage stage, IModule[] modules) = WindowedComposition();
        using EngineScope scope = new EngineScope(modules: modules);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Window window = stage.Window!;

        harness.PushCloseRequested(window);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(Engine.ExitQueued, Is.True);
        Assert.That(window.IsDestroyed, Is.True);
    }

    [Test]
    [RequiresGpu]
    public void OtherKeysAndEscapeReleaseDoNotQuit()
    {
        (WindowingHarness harness, ModuleStage stage, IModule[] modules) = WindowedComposition();
        using EngineScope scope = new EngineScope(modules: modules);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Window window = stage.Window!;
        // The test's own handler, so "did not quit" cannot pass by the keys never having arrived.
        int keysDelivered = 0;
        window.Key += (w, key) => keysDelivered += 1;

        harness.PushKey(window, new KeyEventData(KeyCode.Space, default, pressed: true, repeat: false, cancelled: false, KeyModifiers.None));
        harness.PushKey(window, new KeyEventData(KeyCode.Escape, default, pressed: false, repeat: false, cancelled: false, KeyModifiers.None));
        harness.PushResized(window, 800, 600);
        harness.PushFocusChanged(window, false);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(keysDelivered, Is.EqualTo(2));
        Assert.That(Engine.ExitQueued, Is.False);
        Assert.That(window.IsDestroyed, Is.False);
        Assert.That(window.Width, Is.EqualTo(800u));
    }
}
