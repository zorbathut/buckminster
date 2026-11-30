using System;
using System.Collections.Generic;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The static Engine lifecycle: Initialize / Shutdown cycles within one process, with Initialize resetting all static state so each test owns a full cycle.
[TestFixture]
public class EngineGlobalsTests
{
    [TearDown]
    public void TearDown()
    {
        // These tests manage cycles by hand; this keeps a failure mid-cycle from cascading "already initialized" into every later test.
        Engine.Shutdown();
    }

    private class ModuleJournal : IModule
    {
        private readonly List<string> journal;
        private readonly string name;
        private readonly Type[] dependencies;

        public ModuleJournal(List<string> journal, string name, params Type[] dependencies)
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
        }

        public void Tick(double dt)
        {
            journal.Add($"tick {name}");
        }
    }

    // Distinct concrete types, since the registry keys by concrete type.
    private class ModuleAlpha : ModuleJournal
    {
        public ModuleAlpha(List<string> journal) : base(journal, "alpha")
        {
        }
    }

    private class ModuleBravo : ModuleJournal
    {
        public ModuleBravo(List<string> journal) : base(journal, "bravo", typeof(ModuleAlpha))
        {
        }
    }

    private class ModuleObservesLifecycle : IModule
    {
        public readonly List<LifecycleEvent> Observed = new List<LifecycleEvent>();

        public Type[] Dependencies
        {
            get { return Type.EmptyTypes; }
        }

        public void Initialize()
        {
            Engine.Lifecycle += Observed.Add;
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
    public void TwoFullCyclesLeaveNoBleedThrough()
    {
        // Cycle 1: dirty every piece of static state.
        List<string> journal = new List<string>();
        List<LifecycleEvent> firstCycleObserved = new List<LifecycleEvent>();
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { new ModuleAlpha(journal) });
        Engine.Lifecycle += firstCycleObserved.Add;
        MainLoop.FixedStep = 1.0 / 30.0;
        Engine.PumpEvents();
        Engine.Tick(0.016);
        Engine.QueueExit();
        Assert.That(Engine.IsReady, Is.True);
        Assert.That(Engine.TickCount, Is.EqualTo(1));
        Assert.That(Engine.ExitQueued, Is.True);
        Engine.Shutdown();

        // Cycle 2: virgin state, and the cycle-1 subscriber must be gone.
        List<string> secondJournal = new List<string>();
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { new ModuleAlpha(secondJournal) });
        Assert.That(Engine.IsReady, Is.False);
        Assert.That(Engine.TickCount, Is.Zero);
        Assert.That(Engine.ExitQueued, Is.False);
        Engine.PumpEvents();
        Engine.NotifyLifecycle(LifecycleEvent.Suspended);
        Assert.That(firstCycleObserved, Is.Empty);
        Engine.Tick(0.016);
        Assert.That(Engine.TickCount, Is.EqualTo(1));
        // MainLoop's pacing knob is cycle state too.
        Assert.That(MainLoop.FixedStep, Is.EqualTo(1.0 / 60.0));
        Engine.Shutdown();
        // Cycle 2's shutdown must not have re-run cycle 1's module.
        Assert.That(journal, Is.EqualTo(new[] { "init alpha", "tick alpha", "shutdown alpha" }));
        Assert.That(secondJournal, Is.EqualTo(new[] { "init alpha", "tick alpha", "shutdown alpha" }));
    }

    [Test]
    public void ShutdownRunsModuleShutdownInReverseInitOrder()
    {
        List<string> journal = new List<string>();
        // Registered dependent-first, so init runs alpha, bravo and shutdown must run bravo, alpha.
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { new ModuleBravo(journal), new ModuleAlpha(journal) });
        Engine.PumpEvents();
        Engine.Shutdown();
        Assert.That(journal, Is.EqualTo(new[] { "init alpha", "init bravo", "shutdown bravo", "shutdown alpha" }));
    }

    [Test]
    public void ShutdownBeforeReadyRunsNoModuleShutdowns()
    {
        // Modules whose Initialize never ran must not see Shutdown.
        List<string> journal = new List<string>();
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { new ModuleAlpha(journal) });
        Engine.Shutdown();
        Assert.That(journal, Is.Empty);
    }

    [Test]
    public void ShutdownIsIdempotentAndCallsAfterShutdownThrow()
    {
        Engine.Initialize(EngineScope.ConfigTest, record => { }, Array.Empty<IModule>());
        Engine.PumpEvents();
        Engine.Shutdown();
        Engine.Shutdown();
        Assert.Throws<InvalidOperationException>(Engine.PumpEvents);
        Assert.Throws<InvalidOperationException>(() => Engine.Tick(0.016));
        Assert.Throws<InvalidOperationException>(Engine.Render);
        Assert.Throws<InvalidOperationException>(Engine.QueueExit);
        Assert.Throws<InvalidOperationException>(() => Engine.NotifyLifecycle(LifecycleEvent.Resumed));
    }

    [Test]
    public void InitializeTwiceWithoutShutdownThrows()
    {
        Engine.Initialize(EngineScope.ConfigTest, record => { }, Array.Empty<IModule>());
        Assert.Throws<InvalidOperationException>(() => Engine.Initialize(EngineScope.ConfigTest, record => { }, Array.Empty<IModule>()));
        Engine.Shutdown();
    }

    [Test]
    public void PostShutdownReadsStayValidUntilTheNextInitialize()
    {
        Engine.Initialize(EngineScope.ConfigTest, record => { }, Array.Empty<IModule>());
        Engine.PumpEvents();
        Engine.Tick(0.016);
        Engine.QueueExit();
        Engine.Shutdown();
        // The reset happens at the next Initialize, not here.
        Assert.That(Engine.ExitQueued, Is.True);
        Assert.That(Engine.TickCount, Is.EqualTo(1));
        Assert.That(Engine.IsReady, Is.True);
    }

    [Test]
    public void LifecycleEventReachesModuleSubscribers()
    {
        // No host produces these yet, so this is the channel's only exercise.
        ModuleObservesLifecycle module = new ModuleObservesLifecycle();
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { module });
        Engine.PumpEvents();
        Engine.NotifyLifecycle(LifecycleEvent.FocusLost);
        Engine.NotifyLifecycle(LifecycleEvent.Suspended);
        Assert.That(module.Observed, Is.EqualTo(new[] { LifecycleEvent.FocusLost, LifecycleEvent.Suspended }));
        Engine.Shutdown();
    }

    private class ModuleThrowsInInit : IModule
    {
        public Type[] Dependencies
        {
            // Depends on alpha so there is a completed prefix.
            get { return new[] { typeof(ModuleAlpha) }; }
        }

        public void Initialize()
        {
            throw new InvalidOperationException("deliberate init failure");
        }

        public void Shutdown()
        {
            throw new InvalidOperationException("Shutdown must never run for a module whose Initialize failed");
        }

        public void PumpEvents()
        {
        }

        public void Tick(double dt)
        {
        }
    }

    private class ModuleShutdownThrows : IModule
    {
        private readonly List<string> journal;

        public ModuleShutdownThrows(List<string> journal)
        {
            this.journal = journal;
        }

        public Type[] Dependencies
        {
            get { return Type.EmptyTypes; }
        }

        public void Initialize()
        {
            journal.Add("init thrower");
        }

        public void Shutdown()
        {
            journal.Add("shutdown thrower");
            throw new InvalidOperationException("deliberate shutdown failure");
        }

        public void PumpEvents()
        {
        }

        public void Tick(double dt)
        {
        }
    }

    [Test]
    public void FailedInitTearsDownTheCompletedPrefixOnly()
    {
        // Only alpha completed, so Shutdown runs exactly "shutdown alpha"; the failed module's Shutdown throws if run.
        List<string> journal = new List<string>();
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { new ModuleAlpha(journal), new ModuleThrowsInInit() });
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(Engine.PumpEvents)!;
        Assert.That(error.Message, Does.Contain("deliberate init failure"));
        Engine.Shutdown();
        Assert.That(journal, Is.EqualTo(new[] { "init alpha", "shutdown alpha" }));
    }

    [Test]
    public void ThrowingModuleShutdownIsReportedAndTeardownContinues()
    {
        // A throwing module Shutdown is logged and the walk continues: earlier modules still tear down, and Shutdown completes.
        List<string> journal = new List<string>();
        List<string> reported = new List<string>();
        Engine.Initialize(EngineScope.ConfigTest, record => reported.Add(record.Message), new IModule[] { new ModuleAlpha(journal), new ModuleShutdownThrows(journal) });
        Engine.PumpEvents();
        Engine.Shutdown();
        Assert.That(journal, Is.EqualTo(new[] { "init alpha", "init thrower", "shutdown thrower", "shutdown alpha" }));
        Assert.That(reported.FindAll(message => message.Contains("threw during Shutdown")), Has.Count.EqualTo(1));
        Assert.That(reported.FindAll(message => message.Contains("deliberate shutdown failure")), Has.Count.EqualTo(1));
    }

    private class ModuleCycleA : IModule
    {
        public Type[] Dependencies
        {
            get { return new[] { typeof(ModuleCycleB) }; }
        }

        public void Initialize()
        {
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

    private class ModuleCycleB : IModule
    {
        public Type[] Dependencies
        {
            get { return new[] { typeof(ModuleCycleA) }; }
        }

        public void Initialize()
        {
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
    public void FailedInit_CallerFault_RefusedAsInvalidOperationUntilReinitialize()
    {
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { new ModuleCycleA(), new ModuleCycleB() });
        InvalidOperationException original = Assert.Throws<InvalidOperationException>(Engine.PumpEvents)!;
        // Re-pumping must not re-run what initialized before the failure, and the pre-Ready no-ops refuse too.
        AssertLatched<InvalidOperationException>(original);
        Assert.That(Engine.IsReady, Is.False);
        // Recovery: Shutdown + a fresh Initialize.
        Engine.Shutdown();
        Engine.Initialize(EngineScope.ConfigTest, record => { }, Array.Empty<IModule>());
        Engine.PumpEvents();
        Assert.That(Engine.IsReady, Is.True);
        Engine.Shutdown();
    }

    [Test]
    public void FailedInit_ExternalFault_RefusedAsInvalidOperation()
    {
        // A dependency's fault stalls the init but is not the engine's bug, so the refusal must not relabel it internal.
        ModuleFaultsOnCue module = new ModuleFaultsOnCue();
        module.OnInitialize = () =>
        {
            RidDemesne demesne = Native.DemesneCreate();
            try
            {
                Native.DemesneTestExternalFault(demesne);
            }
            finally
            {
                Native.DemesneDestroy(demesne);
            }
        };
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { module });
        EngineExternalException original = Assert.Throws<EngineExternalException>(Engine.PumpEvents)!;
        AssertLatched<InvalidOperationException>(original);
        AssertRecoversAfterReinitialize();
    }

    [Test]
    public void FailedInit_InternalFault_RefusedAsInternal()
    {
        ModuleFaultsOnCue module = new ModuleFaultsOnCue();
        module.OnInitialize = Native.TestPanic;
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { module });
        EngineInternalException original = Assert.Throws<EngineInternalException>(Engine.PumpEvents)!;
        AssertLatched<EngineInternalException>(original);
        AssertRecoversAfterReinitialize();
    }

    // Runs each hook at its entry point, so a test can fault the engine from exactly one of them.
    private sealed class ModuleFaultsOnCue : IModule, IModuleRender
    {
        public Action? OnInitialize;
        public Action? OnShutdown;
        public Action? OnPump;
        public Action? OnTick;
        public Action? OnRender;

        public Type[] Dependencies
        {
            get { return Type.EmptyTypes; }
        }

        public void Initialize()
        {
            OnInitialize?.Invoke();
        }

        public void Shutdown()
        {
            OnShutdown?.Invoke();
        }

        public void PumpEvents()
        {
            OnPump?.Invoke();
        }

        public void Tick(double dt)
        {
            OnTick?.Invoke();
        }

        public void Render()
        {
            OnRender?.Invoke();
        }
    }

    // Every latched entry point refuses, wrapping the fault that latched it in an exception of the same attribution: internal for an internal fault, a caller-fault refusal for anything else.
    private static void AssertLatched<TRefusal>(Exception original) where TRefusal : Exception
    {
        foreach (Action entry in new Action[] { Engine.PumpEvents, () => Engine.Tick(0.016), Engine.Render })
        {
            Exception refused = Assert.Throws<TRefusal>(() => entry())!;
            Assert.That(refused.InnerException, Is.SameAs(original));
        }
    }

    private static void AssertRecoversAfterReinitialize()
    {
        Engine.Shutdown();
        Engine.Initialize(EngineScope.ConfigTest, record => { }, Array.Empty<IModule>());
        Engine.PumpEvents();
        Engine.Tick(0.016);
        Engine.Render();
        Assert.That(Engine.TickCount, Is.EqualTo(1));
        Engine.Shutdown();
    }

    [Test]
    public void InternalFaultInPumpEventsLatchesUntilReinitialize()
    {
        ModuleFaultsOnCue module = new ModuleFaultsOnCue();
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { module });
        Engine.PumpEvents();
        module.OnPump = Native.TestPanic;
        EngineInternalException original = Assert.Throws<EngineInternalException>(Engine.PumpEvents)!;
        module.OnPump = null;
        AssertLatched<EngineInternalException>(original);
        AssertRecoversAfterReinitialize();
    }

    [Test]
    public void InternalFaultInRenderLatchesUntilReinitialize()
    {
        ModuleFaultsOnCue module = new ModuleFaultsOnCue();
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { module });
        Engine.PumpEvents();
        module.OnRender = Native.TestPanic;
        EngineInternalException original = Assert.Throws<EngineInternalException>(Engine.Render)!;
        module.OnRender = null;
        AssertLatched<EngineInternalException>(original);
        AssertRecoversAfterReinitialize();
    }

    [Test]
    public void DemesnePanicInTickLatchesTheEngine()
    {
        // The Rust side poisons only the demesne; the C# latch carries the fault engine-wide.
        ModuleFaultsOnCue module = new ModuleFaultsOnCue();
        RidDemesne demesne = default;
        module.OnInitialize = () => demesne = Native.DemesneCreate();
        module.OnShutdown = () => Native.DemesneDestroy(demesne);
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { module });
        Engine.PumpEvents();
        module.OnTick = () => Native.DemesneTestPanic(demesne);
        EngineInternalException original = Assert.Throws<EngineInternalException>(() => Engine.Tick(0.016))!;
        module.OnTick = null;
        Assert.That(Engine.TickCount, Is.Zero);
        AssertLatched<EngineInternalException>(original);
        // Shutdown still tears down, destroying the poisoned demesne.
        AssertRecoversAfterReinitialize();
    }

    [Test]
    public void CallerAndExternalFaultsEscapingAnEntryPointDoNotLatch()
    {
        ModuleFaultsOnCue module = new ModuleFaultsOnCue();
        RidDemesne demesne = default;
        module.OnInitialize = () => demesne = Native.DemesneCreate();
        module.OnShutdown = () => Native.DemesneDestroy(demesne);
        Engine.Initialize(EngineScope.ConfigTest, record => { }, new IModule[] { module });
        Engine.PumpEvents();
        module.OnTick = () => throw new InvalidOperationException("deliberate caller-fault stand-in");
        Assert.Throws<InvalidOperationException>(() => Engine.Tick(0.016));
        module.OnTick = () => Native.DemesneTestExternalFault(demesne);
        Assert.Throws<EngineExternalException>(() => Engine.Tick(0.016));
        module.OnTick = null;
        Engine.PumpEvents();
        Engine.Tick(0.016);
        Engine.Render();
        Assert.That(Engine.TickCount, Is.EqualTo(1));
        Engine.Shutdown();
    }
}
