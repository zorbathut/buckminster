using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Usergame.Demo;
using NUnit.Framework;

namespace Buckminster.Tests;

// The demo usergame end to end, in-process, through EngineScope's deterministic IterateWithElapsed instead of the wall clock.
[TestFixture]
public class UsergameDemoTests
{
    [Test]
    public void DemoRunsToExactlyOneHundredTicks()
    {
        using EngineScope scope = new EngineScope(modules: new UsergameDemo().Modules(new UsergameContext("test", Array.Empty<IModule>(), Array.Empty<IModule>())).ToArray());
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

    // The host's half faked by the shared harness, so the usergame sees a ModuleWindow and composes its windowed half; events reach the demo the way live ones do. The render half is dropped: the harness's platform can't present, and the windowed smoke covers rendering.
    private static (WindowingHarness Harness, ModuleDemoWindowed Demo, IModule[] Modules) WindowedComposition()
    {
        WindowingHarness harness = new WindowingHarness();
        // The project lists the gamepad package, whose module the host boots between its own and the game's.
        ModuleGamepad gamepads = new ModuleGamepad();
        List<IModule> usergame = new UsergameDemo().Modules(new UsergameContext("test", harness.Modules, new IModule[] { gamepads })).ToList();
        ModuleDemoWindowed demo = usergame.OfType<ModuleDemoWindowed>().Single();
        List<IModule> modules = new List<IModule>(harness.Modules);
        modules.Add(gamepads);
        modules.Add(demo);
        return (harness, demo, modules.ToArray());
    }

    [Test]
    public void EscapeQuitsTheWindowedDemo()
    {
        (WindowingHarness harness, ModuleDemoWindowed demo, IModule[] modules) = WindowedComposition();
        using EngineScope scope = new EngineScope(modules: modules);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Window window = demo.Window!;
        Assert.That(Engine.ExitQueued, Is.False);

        harness.PushKey(window, new KeyEventData(KeyCode.Escape, default, pressed: true, repeat: false, cancelled: false, KeyModifiers.None));
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(Engine.ExitQueued, Is.True);
        Assert.That(window.IsDestroyed, Is.True);
    }

    [Test]
    public void CloseButtonQuitsTheWindowedDemo()
    {
        (WindowingHarness harness, ModuleDemoWindowed demo, IModule[] modules) = WindowedComposition();
        using EngineScope scope = new EngineScope(modules: modules);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Window window = demo.Window!;

        harness.PushCloseRequested(window);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(Engine.ExitQueued, Is.True);
        Assert.That(window.IsDestroyed, Is.True);
    }

    [Test]
    public void OtherKeysAndEscapeReleaseDoNotQuit()
    {
        (WindowingHarness harness, ModuleDemoWindowed demo, IModule[] modules) = WindowedComposition();
        using EngineScope scope = new EngineScope(modules: modules);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Window window = demo.Window!;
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
