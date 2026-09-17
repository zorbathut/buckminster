using System.Collections.Generic;
using System.Linq;
using Buckminster.Usergame.Demo;
using NUnit.Framework;

namespace Buckminster.Tests;

// The demo usergame end-to-end, in-process: the same boot-list/MainLoop cycle the desktop host runs (driven through the deterministic IterateWithElapsed instead of the wall clock), so the wasm cells get demo AND pacing coverage the native-only smoke row can't give them.
[TestFixture]
public class UsergameDemoTests
{
    [Test]
    public void DemoRunsToExactlyOneHundredTicks()
    {
        using EngineScope scope = new EngineScope(modules: UsergameDemo.Modules());
        // One fixed step of elapsed per iterate: the first latches Ready (no ticks), each later one runs exactly one. Runaway bound well above 100 so "never exited" reads as its own failure, not an off-by-one.
        int iterates = 0;
        while (!Engine.ExitQueued && iterates < 1000)
        {
            MainLoop.IterateWithElapsed(MainLoop.FixedStep);
            iterates += 1;
        }
        Assert.That(Engine.ExitQueued, Is.True, $"ExitQueued never set after {Engine.TickCount} ticks");
        Assert.That(Engine.TickCount, Is.EqualTo(100));
    }

    // The windowed composition with the host's half faked: the shared harness stands in for the platform, and events reach the demo the way live ones do.
    private static (WindowingHarness Harness, ModuleDemoWindowed Demo, IModule[] Modules) WindowedComposition()
    {
        WindowingHarness harness = new WindowingHarness();
        IModule[] usergame = UsergameDemo.ModulesWindowed(harness.ModuleWindow);
        List<IModule> modules = new List<IModule>(harness.Modules);
        modules.AddRange(usergame);
        // Found by type rather than position, the way the desktop host finds it.
        ModuleDemoWindowed demo = usergame.OfType<ModuleDemoWindowed>().Single();
        return (harness, demo, modules.ToArray());
    }

    [Test]
    public void EscapeQuitsTheWindowedDemo()
    {
        (WindowingHarness harness, ModuleDemoWindowed demo, IModule[] modules) = WindowedComposition();
        using EngineScope scope = new EngineScope(modules: modules);
        MainLoop.IterateWithElapsed(MainLoop.FixedStep);
        Window window = demo.Window!;
        Assert.That(Engine.ExitQueued, Is.False);

        harness.PushKey(window, new KeyEventData(KeyCode.Escape, pressed: true, repeat: false, KeyModifiers.None));
        MainLoop.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(Engine.ExitQueued, Is.True);
        Assert.That(window.IsDestroyed, Is.True);
    }

    [Test]
    public void CloseButtonQuitsTheWindowedDemo()
    {
        (WindowingHarness harness, ModuleDemoWindowed demo, IModule[] modules) = WindowedComposition();
        using EngineScope scope = new EngineScope(modules: modules);
        MainLoop.IterateWithElapsed(MainLoop.FixedStep);
        Window window = demo.Window!;

        harness.PushCloseRequested(window);
        MainLoop.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(Engine.ExitQueued, Is.True);
        Assert.That(window.IsDestroyed, Is.True);
    }

    [Test]
    public void OtherKeysAndEscapeReleaseDoNotQuit()
    {
        (WindowingHarness harness, ModuleDemoWindowed demo, IModule[] modules) = WindowedComposition();
        using EngineScope scope = new EngineScope(modules: modules);
        MainLoop.IterateWithElapsed(MainLoop.FixedStep);
        Window window = demo.Window!;
        // The test's own handler, so "did not quit" cannot pass by the keys never having arrived.
        int keysDelivered = 0;
        window.Key += (w, key) => keysDelivered += 1;

        harness.PushKey(window, new KeyEventData(KeyCode.Space, pressed: true, repeat: false, KeyModifiers.None));
        harness.PushKey(window, new KeyEventData(KeyCode.Escape, pressed: false, repeat: false, KeyModifiers.None));
        harness.PushResized(window, 800, 600);
        harness.PushFocusChanged(window, false);
        MainLoop.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(keysDelivered, Is.EqualTo(2));
        Assert.That(Engine.ExitQueued, Is.False);
        Assert.That(window.IsDestroyed, Is.False);
        Assert.That(window.Width, Is.EqualTo(800u));
    }
}
