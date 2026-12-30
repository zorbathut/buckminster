using System;
using System.Collections.Generic;
using Buckminster.Host;
using NUnit.Framework;

namespace Buckminster.Tests;

// A usergame's Started and Stopping around the run, as HostBoot composes it: Started once every module has started, which with none slow to start (ModuleStartTests) is inside the init pump, and Stopping before any module shuts down, only after a Started that completed.
[TestFixture]
public class UsergameLifecycleTests
{
    // Journals its lifecycle; distinct subclasses so one can depend on another.
    private class ModuleJournaled : IModule
    {
        private readonly List<string> journal;
        private readonly string name;
        private readonly Type[] dependencies;

        public ModuleJournaled(List<string> journal, string name, params Type[] dependencies)
        {
            this.journal = journal;
            this.name = name;
            this.dependencies = dependencies;
        }

        public Type[] Dependencies
        {
            get { return dependencies; }
        }

        public void Initialize()
        {
            journal.Add($"init {name}");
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
    }

    private sealed class ModulePlatformLike : ModuleJournaled
    {
        public ModulePlatformLike(List<string> journal) : base(journal, "platform")
        {
        }
    }

    // Listed before the module it depends on, so it initializes after it but still before the usergame's Started.
    private sealed class ModuleLate : ModuleJournaled
    {
        public ModuleLate(List<string> journal) : base(journal, "late", typeof(ModuleGame))
        {
        }
    }

    private sealed class ModuleGame : ModuleJournaled
    {
        public ModuleGame(List<string> journal) : base(journal, "game")
        {
        }
    }

    private sealed class PlatformFake : IHostPlatform
    {
        public PlatformFake(List<string> journal)
        {
            Modules = new IModule[] { new ModulePlatformLike(journal) };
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

        public Action? OnStarted { get; init; }

        public Action? OnStopping { get; init; }

        public IEnumerable<IModule> Compose(UsergameContext context)
        {
            journal.Add("compose");
            return new IModule[] { new ModuleLate(journal), new ModuleGame(journal) };
        }

        public void Started()
        {
            journal.Add($"started ready={Engine.IsReady}");
            OnStarted?.Invoke();
        }

        public void Stopping()
        {
            journal.Add("stopping");
            OnStopping?.Invoke();
        }
    }

    // A usergame overriding none of the hooks.
    private sealed class UsergameBare : IUsergame
    {
    }

    private static IReadOnlyList<IModule> Boot(IUsergame usergame, List<string> journal)
    {
        return HostBoot.BootList("proj", usergame, Array.Empty<IModule>(), new PlatformFake(journal));
    }

    [Test]
    public void Started_AfterEveryInit_BeforeAnyPump_AndStopping_BeforeAnyShutdown()
    {
        List<string> journal = new List<string>();
        UsergameJournaled usergame = new UsergameJournaled(journal) { OnStarted = () => journal.Add($"found {Engine.Module<ModuleGame>().GetType().Name}") };
        using (EngineScope scope = new EngineScope(modules: Boot(usergame, journal)))
        {
            scope.IterateWithElapsed(0);
            scope.IterateWithElapsed(MainLoop.FixedStep);
            journal.Add("end of run");
        }
        Assert.That(journal, Is.EqualTo(new[]
        {
            "compose",
            "init platform", "init game", "init late",
            "started ready=False", "found ModuleGame",
            // The iterate that initializes pumps once and ticks nothing.
            "pump platform", "pump late", "pump game",
            "pump platform", "pump late", "pump game",
            "tick platform", "tick late", "tick game",
            "end of run",
            "stopping",
            "shutdown late", "shutdown game", "shutdown platform",
        }));
    }

    [Test]
    public void AStartedThatThrows_LatchesTheEngine_AndGetsNoStopping()
    {
        List<string> journal = new List<string>();
        UsergameJournaled usergame = new UsergameJournaled(journal) { OnStarted = () => throw new InvalidOperationException("setup failed") };
        using (EngineScope scope = new EngineScope(modules: Boot(usergame, journal)))
        {
            InvalidOperationException original = Assert.Throws<InvalidOperationException>(Engine.PumpEvents)!;
            Assert.That(original.Message, Is.EqualTo("setup failed"));
            Exception refused = Assert.Throws<InvalidOperationException>(Engine.PumpEvents)!;
            Assert.That(refused.InnerException, Is.SameAs(original));
            Assert.That(Engine.IsReady, Is.False);
        }
        Assert.That(journal, Is.EqualTo(new[] { "compose", "init platform", "init game", "init late", "started ready=False", "shutdown late", "shutdown game", "shutdown platform" }));
    }

    [Test]
    public void AStoppingThatThrows_IsLogged_AndTeardownGoesOn()
    {
        List<string> journal = new List<string>();
        UsergameJournaled usergame = new UsergameJournaled(journal) { OnStopping = () => throw new InvalidOperationException("teardown failed") };
        using (EngineScope scope = new EngineScope(modules: Boot(usergame, journal)))
        {
            scope.Expect(LogLevel.Error, record => record.Message.Contains("teardown failed", StringComparison.Ordinal));
            scope.IterateWithElapsed(0);
        }
        Assert.That(journal.GetRange(journal.Count - 4, 4), Is.EqualTo(new[] { "stopping", "shutdown late", "shutdown game", "shutdown platform" }));
    }

    // The engine is shutting down when Stopping runs, so a game keeps what it needs rather than looking modules up.
    [Test]
    public void InStopping_EngineModule_NoLongerFindsModules()
    {
        List<string> journal = new List<string>();
        Exception? thrown = null;
        UsergameJournaled usergame = new UsergameJournaled(journal)
        {
            OnStopping = () =>
            {
                try
                {
                    Engine.Module<ModuleGame>();
                }
                catch (InvalidOperationException exception)
                {
                    thrown = exception;
                }
            },
        };
        using (EngineScope scope = new EngineScope(modules: Boot(usergame, journal)))
        {
            scope.IterateWithElapsed(0);
        }
        Assert.That(thrown, Is.Not.Null);
    }

    [Test]
    public void ShutdownBeforeAnyPump_RunsNoStopping()
    {
        List<string> journal = new List<string>();
        using (EngineScope scope = new EngineScope(modules: Boot(new UsergameJournaled(journal), journal)))
        {
        }
        Assert.That(journal, Is.EqualTo(new[] { "compose" }));
    }

    [Test]
    public void AUsergameWithNoHooks_ComposesNoModules_AndRuns()
    {
        List<string> journal = new List<string>();
        IReadOnlyList<IModule> modules = Boot(new UsergameBare(), journal);
        Assert.That(modules.Count, Is.EqualTo(2), "the platform's module and the one running the usergame's hooks");
        using EngineScope scope = new EngineScope(modules: modules);
        scope.IterateWithElapsed(0);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(Engine.IsReady, Is.True);
    }
}
