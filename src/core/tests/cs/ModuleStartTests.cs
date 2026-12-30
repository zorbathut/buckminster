using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Host;
using NUnit.Framework;

namespace Buckminster.Tests;

// Modules whose start takes several pumps (IModuleStart): one at a time in init order, holding back readiness and the usergame's Started, with every module's events pumped meanwhile.
[TestFixture]
public class ModuleStartTests
{
    private abstract class ModuleSlow : IModule, IModuleStart, IModuleRender
    {
        private readonly List<string> journal;
        private readonly string name;
        // The starts it takes, the last of which finishes it.
        private int starts;

        protected ModuleSlow(List<string> journal, string name, int starts)
        {
            this.journal = journal;
            this.name = name;
            this.starts = starts;
        }

        public Action? OnStart { get; init; }

        public Type[] Dependencies
        {
            get { return Type.EmptyTypes; }
        }

        public void Initialize()
        {
            journal.Add($"init {name}");
        }

        public bool Start()
        {
            journal.Add($"start {name}");
            OnStart?.Invoke();
            starts -= 1;
            return starts <= 0;
        }

        public void Shutdown()
        {
            journal.Add($"shutdown {name}");
        }

        public void PumpEvents()
        {
            journal.Add($"pump {name}");
        }

        public void Tick(double dt)
        {
            journal.Add($"tick {name}");
        }

        public void Render()
        {
            journal.Add($"render {name}");
        }
    }

    // Distinct types, neither derived from the other, since the usergame's module depends on each by its type.
    private sealed class ModuleSlowFirst : ModuleSlow
    {
        public ModuleSlowFirst(List<string> journal, string name, int starts) : base(journal, name, starts)
        {
        }
    }

    private sealed class ModuleSlowSecond : ModuleSlow
    {
        public ModuleSlowSecond(List<string> journal, string name, int starts) : base(journal, name, starts)
        {
        }
    }

    private sealed class PlatformOf : IHostPlatform
    {
        public PlatformOf(params IModule[] modules)
        {
            Modules = modules;
        }

        public IReadOnlyList<IModule> Modules { get; }
    }

    private sealed class UsergameJournaled : IUsergame
    {
        private readonly List<string> journal;

        public UsergameJournaled(List<string> journal)
        {
            this.journal = journal;
        }

        public void Started()
        {
            journal.Add($"started ready={Engine.IsReady}");
        }

        public void Stopping()
        {
            journal.Add("stopping");
        }
    }

    private static IReadOnlyList<IModule> Boot(List<string> journal, params IModule[] modules)
    {
        return HostBoot.BootList("proj", new UsergameJournaled(journal), Array.Empty<IModule>(), new PlatformOf(modules));
    }

    [Test]
    public void ASlowStart_HoldsBackTheNext_Started_AndTheTicks_WhileEventsArePumped()
    {
        List<string> journal = new List<string>();
        using (EngineScope scope = new EngineScope(modules: Boot(journal, new ModuleSlowFirst(journal, "a", 3), new ModuleSlowSecond(journal, "b", 1))))
        {
            // The iterate that initializes goes on to a pump that delivers events.
            scope.IterateWithElapsed(100);
            Assert.That(journal, Is.EqualTo(new[] { "init a", "init b", "start a", "pump a", "pump b", "start a" }));
            Assert.That(Engine.IsReady, Is.False);
            journal.Clear();
            // Neither of the granular calls runs anything yet.
            Engine.Tick(1);
            Engine.Render();
            Assert.That(journal, Is.Empty);
            scope.IterateWithElapsed(100);
            // The iterate that makes it ready delivers what came meanwhile, and none of the time counts.
            Assert.That(journal, Is.EqualTo(new[] { "pump a", "pump b", "start a", "start b", "started ready=False", "pump a", "pump b" }));
            Assert.That((Engine.IsReady, Engine.TickCount), Is.EqualTo((true, 0ul)));
            journal.Clear();
            scope.IterateWithElapsed(MainLoop.FixedStep);
            Assert.That(journal, Is.EqualTo(new[] { "pump a", "pump b", "tick a", "tick b", "render a", "render b" }));
            journal.Clear();
        }
        Assert.That(journal, Is.EqualTo(new[] { "stopping", "shutdown b", "shutdown a" }));
    }

    [Test]
    public void AStartThatThrows_LatchesTheEngine_AndItsModuleShutsDown()
    {
        List<string> journal = new List<string>();
        ModuleSlow slow = new ModuleSlowFirst(journal, "a", 1) { OnStart = () => throw new InvalidOperationException("start failed") };
        using (EngineScope scope = new EngineScope(modules: Boot(journal, slow)))
        {
            InvalidOperationException original = Assert.Throws<InvalidOperationException>(() => scope.IterateWithElapsed(0))!;
            Assert.That(original.Message, Is.EqualTo("start failed"));
            Assert.That(Assert.Throws<InvalidOperationException>(() => scope.IterateWithElapsed(0))!.InnerException, Is.SameAs(original));
        }
        Assert.That(journal, Is.EqualTo(new[] { "init a", "start a", "shutdown a" }), "the start isn't retried, and a usergame that never started doesn't stop");
    }

    // It would run the same Start again, from inside itself.
    [Test]
    public void AStart_CantPumpTheEngine()
    {
        List<string> journal = new List<string>();
        Exception? refused = null;
        ModuleSlow slow = new ModuleSlowFirst(journal, "a", 1) { OnStart = () => refused = Assert.Throws<InvalidOperationException>(Engine.PumpEvents) };
        using EngineScope scope = new EngineScope(modules: Boot(journal, slow));
        scope.IterateWithElapsed(0);
        Assert.That(refused, Is.Not.Null);
        Assert.That(Engine.IsReady, Is.True);
    }

    [Test]
    public void OnceExitIsQueued_NothingMoreStarts()
    {
        List<string> journal = new List<string>();
        using (EngineScope scope = new EngineScope(modules: Boot(journal, new ModuleSlowFirst(journal, "a", 1) { OnStart = Engine.QueueExit })))
        {
            scope.IterateWithElapsed(0);
            scope.IterateWithElapsed(0);
            Assert.That(Engine.IsReady, Is.False);
        }
        Assert.That(journal.Where(entry => !entry.StartsWith("pump", StringComparison.Ordinal)), Is.EqualTo(new[] { "init a", "start a", "shutdown a" }));
    }

    [Test]
    public void WhileSuspended_NothingStarts_AndResumingGoesOn()
    {
        List<string> journal = new List<string>();
        using EngineScope scope = new EngineScope(modules: Boot(journal, new ModuleSlowFirst(journal, "a", 4)));
        scope.IterateWithElapsed(0);
        Engine.DeliverLifecycle(LifecycleEvent.Suspended);
        journal.Clear();
        scope.IterateWithElapsed(0);
        Assert.That(journal, Is.EqualTo(new[] { "pump a" }));
        Engine.DeliverLifecycle(LifecycleEvent.Resumed);
        scope.IterateWithElapsed(0);
        Assert.That(journal, Is.EqualTo(new[] { "pump a", "pump a", "start a" }));
        scope.IterateWithElapsed(0);
        Assert.That(Engine.IsReady, Is.True);
    }
}
