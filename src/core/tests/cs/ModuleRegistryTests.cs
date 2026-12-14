using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Buckminster.Tests;

// The module registry's ordering (init: stable topological with boot-list tiebreak; tick: boot-list), its peer lookup (Engine.Module<T>, and dependencies named by a base type or interface), and its loud failures (cycles, missing or ambiguous dependencies, duplicates).
[TestFixture]
public class ModuleRegistryTests
{
    // Test modules record their lifecycle into a shared journal.
    private class ModuleRecorder : IModule
    {
        private readonly List<string> journal;
        private readonly string name;
        private readonly Type[] dependencies;

        public ModuleRecorder(List<string> journal, string name, params Type[] dependencies)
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
        }

        public void PumpEvents()
        {
        }

        public void Tick(double dt)
        {
            journal.Add($"tick {name}");
        }
    }

    // Distinct concrete types, since a dependency names a type exactly one module must be, and ModuleRecorder instances can't depend on each other.
    private class ModuleAlpha : ModuleRecorder
    {
        public ModuleAlpha(List<string> journal) : base(journal, "alpha")
        {
        }
    }

    private class ModuleBravo : ModuleRecorder
    {
        public ModuleBravo(List<string> journal) : base(journal, "bravo", typeof(ModuleAlpha))
        {
        }
    }

    private class ModuleCharlie : ModuleRecorder
    {
        public ModuleCharlie(List<string> journal) : base(journal, "charlie", typeof(ModuleBravo))
        {
        }
    }

    private class ModuleEmpty : IModule
    {
        private readonly Type[] dependencies;

        public ModuleEmpty(params Type[] dependencies)
        {
            this.dependencies = dependencies;
        }

        public Type[] Dependencies
        {
            get { return dependencies; }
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

    private class ModuleCycleA : ModuleEmpty
    {
        public ModuleCycleA() : base(typeof(ModuleCycleB))
        {
        }
    }

    private class ModuleCycleB : ModuleEmpty
    {
        public ModuleCycleB() : base(typeof(ModuleCycleA))
        {
        }
    }

    private class ModuleCycleSelf : ModuleEmpty
    {
        public ModuleCycleSelf() : base(typeof(ModuleCycleSelf))
        {
        }
    }

    // Leads into the cycle without being part of it, exercising DescribeCycle's lead-in trim.
    private class ModuleChain : ModuleEmpty
    {
        public ModuleChain() : base(typeof(ModuleCycleA))
        {
        }
    }

    private interface IServiceFake
    {
    }

    private sealed class ModuleServing : ModuleRecorder, IServiceFake
    {
        public ModuleServing(List<string> journal, string name) : base(journal, name)
        {
        }
    }

    private sealed class ModuleNeedingService : ModuleRecorder
    {
        public ModuleNeedingService(List<string> journal) : base(journal, "needing", typeof(IServiceFake))
        {
        }
    }

    // Two distinct types serving IServiceFake, for the ambiguity cases.
    private sealed class ModuleServingToo : IModule, IServiceFake
    {
        public Type[] Dependencies
        {
            get { return Type.EmptyTypes; }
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
    public void InterfaceDependency_InitializesItsImplementerFirst()
    {
        List<string> journal = new List<string>();
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleNeedingService(journal), new ModuleServing(journal, "serving") });
        Engine.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "init serving", "init needing" }));
    }

    [Test]
    public void InterfaceDependency_ServedByNone_ThrowsNamingModuleAndInterface()
    {
        List<string> journal = new List<string>();
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleNeedingService(journal) });
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(Engine.PumpEvents)!;
        Assert.That(error.Message, Does.Contain("ModuleNeedingService"));
        Assert.That(error.Message, Does.Contain("IServiceFake"));
        Assert.That(journal, Is.Empty);
    }

    [Test]
    public void InterfaceDependency_ServedByTwo_ThrowsNamingBoth()
    {
        List<string> journal = new List<string>();
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleServing(journal, "serving"), new ModuleServingToo(), new ModuleNeedingService(journal) });
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(Engine.PumpEvents)!;
        Assert.That(error.Message, Does.Contain("ModuleServing "));
        Assert.That(error.Message, Does.Contain("ModuleServingToo"));
        Assert.That(journal, Is.Empty);
    }

    [Test]
    public void Module_FindsByConcreteTypeAndByInterface()
    {
        List<string> journal = new List<string>();
        ModuleServing serving = new ModuleServing(journal, "serving");
        ModuleAlpha alpha = new ModuleAlpha(journal);
        using EngineScope scope = new EngineScope(modules: new IModule[] { alpha, serving });
        Engine.PumpEvents();
        Assert.That(Engine.Module<ModuleAlpha>(), Is.SameAs(alpha));
        Assert.That(Engine.Module<IServiceFake>(), Is.SameAs(serving));
    }

    [Test]
    public void Module_NoneOrTwo_Throws()
    {
        List<string> journal = new List<string>();
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleServing(journal, "serving"), new ModuleServingToo() });
        Engine.PumpEvents();
        Assert.Throws<InvalidOperationException>(() => Engine.Module<ModuleAlpha>());
        Assert.Throws<InvalidOperationException>(() => Engine.Module<IServiceFake>());
    }

    private sealed class ModuleLookupProbe : IModule
    {
        public Exception? Caught { get; private set; }

        public Type[] Dependencies
        {
            get { return Type.EmptyTypes; }
        }

        public void Initialize()
        {
            try
            {
                Engine.Module<IServiceFake>();
            }
            catch (InvalidOperationException exception)
            {
                Caught = exception;
            }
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
    public void Module_NotYetInitialized_Throws()
    {
        List<string> journal = new List<string>();
        // Listed first and not depending on the service, so it initializes before it and its lookup is refused.
        ModuleLookupProbe probe = new ModuleLookupProbe();
        using EngineScope scope = new EngineScope(modules: new IModule[] { probe, new ModuleServing(journal, "serving") });
        Assert.Throws<InvalidOperationException>(() => Engine.Module<IServiceFake>());
        Engine.PumpEvents();
        Assert.That(probe.Caught, Is.Not.Null);
        Assert.That(probe.Caught!.Message, Does.Contain("ModuleServing"));
        Assert.That(Engine.Module<IServiceFake>(), Is.Not.Null);
    }

    private sealed class ModuleServingItself : IModule, IServiceFake
    {
        public Type[] Dependencies
        {
            get { return new[] { typeof(IServiceFake) }; }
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
    public void InterfaceDependency_ServedByItself_IsACycle()
    {
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleServingItself() });
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(Engine.PumpEvents)!;
        Assert.That(error.Message, Does.Contain("ModuleServingItself -> ModuleServingItself"));
    }

    [Test]
    public void InitIsTopoOrderTickIsBootListOrder()
    {
        List<string> journal = new List<string>();
        // Listed dependent-first: init reorders, tick must not.
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleBravo(journal), new ModuleAlpha(journal) });
        Engine.PumpEvents();
        Engine.Tick(0.016);
        Assert.That(journal, Is.EqualTo(new[] { "init alpha", "init bravo", "tick bravo", "tick alpha" }));
    }

    [Test]
    public void IndependentModulesInitInBootListOrder()
    {
        List<string> journal = new List<string>();
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleBravo(journal), new ModuleAlpha(journal), new ModuleCharlie(journal) });
        Engine.PumpEvents();
        // Alpha before bravo before charlie; the stable tiebreak keeps everything else in boot-list order.
        Assert.That(journal, Is.EqualTo(new[] { "init alpha", "init bravo", "init charlie" }));
    }

    [Test]
    public void CycleThrowsNamingThePath()
    {
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleCycleA(), new ModuleCycleB() });
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(Engine.PumpEvents)!;
        Assert.That(error.Message, Does.Contain("ModuleCycleA -> ModuleCycleB -> ModuleCycleA"));
    }

    [Test]
    public void MissingDependencyThrowsNamingModuleAndDependency()
    {
        List<string> journal = new List<string>();
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleBravo(journal) });
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(Engine.PumpEvents)!;
        Assert.That(error.Message, Does.Contain("ModuleBravo"));
        Assert.That(error.Message, Does.Contain("ModuleAlpha"));
    }

    [Test]
    public void DuplicateConcreteTypeThrowsAtInitialize()
    {
        List<string> journal = new List<string>();
        // The failed Initialize must leave the process clean for the next cycle.
        Assert.Throws<InvalidOperationException>(() => new EngineScope(modules: new IModule[] { new ModuleAlpha(journal), new ModuleAlpha(journal) }));
        using EngineScope scope = new EngineScope();
    }

    [Test]
    public void SelfDependencyIsACycle()
    {
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleCycleSelf() });
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(Engine.PumpEvents)!;
        Assert.That(error.Message, Does.Contain("ModuleCycleSelf -> ModuleCycleSelf"));
    }

    [Test]
    public void CycleMessageTrimsTheLeadInChain()
    {
        // Listed first, so the cycle walk must trim it out of the reported loop.
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleChain(), new ModuleCycleA(), new ModuleCycleB() });
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(Engine.PumpEvents)!;
        Assert.That(error.Message, Does.Contain("ModuleCycleA -> ModuleCycleB -> ModuleCycleA"));
        Assert.That(error.Message, Does.Not.Contain("ModuleChain"));
    }

    [Test]
    public void TickBeforeReadyIsANoOp()
    {
        List<string> journal = new List<string>();
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleAlpha(journal) });
        // Hosts pump and tick until Ready, so a pre-Ready Tick must be harmless.
        Engine.Tick(0.016);
        Assert.That(Engine.IsReady, Is.False);
        Assert.That(Engine.TickCount, Is.Zero);
        Assert.That(journal, Is.Empty);
        Engine.PumpEvents();
        Assert.That(Engine.IsReady, Is.True);
        Engine.Tick(0.016);
        Assert.That(Engine.TickCount, Is.EqualTo(1));
        Assert.That(journal, Is.EqualTo(new[] { "init alpha", "tick alpha" }));
    }

    [Test]
    public void TickCountCountsCompletedTicks()
    {
        using EngineScope scope = new EngineScope();
        Engine.PumpEvents();
        Engine.Tick(0.016);
        Engine.Tick(0.016);
        Engine.Tick(0.016);
        Assert.That(Engine.TickCount, Is.EqualTo(3));
    }

    // The records announcing that every module initialized, as the project smokes read them.
    private static List<string> ModulesInitializedRecords(List<string> messages)
    {
        return messages.FindAll(message => message.StartsWith(Engine.ModulesInitialized, StringComparison.Ordinal));
    }

    [Test]
    public void ModulesInitialized_ListsFullNamesInInitOrder_OncePerCycle()
    {
        List<string> journal = new List<string>();
        for (int cycle = 0; cycle < 2; cycle++)
        {
            List<string> messages = new List<string>();
            using (EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleCharlie(journal), new ModuleAlpha(journal), new ModuleBravo(journal) }, observe: record => messages.Add(record.Message)))
            {
                Engine.PumpEvents();
                Engine.PumpEvents();
            }
            string expected = $"{Engine.ModulesInitialized} {typeof(ModuleAlpha).FullName}, {typeof(ModuleBravo).FullName}, {typeof(ModuleCharlie).FullName}";
            Assert.That(ModulesInitializedRecords(messages), Is.EqualTo(new[] { expected }), $"cycle {cycle}");
        }
    }

    [Test]
    public void ModulesInitialized_NotLoggedWhenInitializationFails()
    {
        List<string> journal = new List<string>();
        List<string> messages = new List<string>();
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleAlpha(journal), new ModuleNeedingService(journal) }, observe: record => messages.Add(record.Message));
        Assert.Throws<InvalidOperationException>(Engine.PumpEvents);
        Assert.That(ModulesInitializedRecords(messages), Is.Empty);
    }
}
