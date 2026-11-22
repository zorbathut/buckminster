using System;
using NUnit.Framework;

namespace Buckminster.Tests;

// Engine.QueueExit / ExitQueued: the engine itself never acts on the flag; the host loop honors it, and MainLoop's mid-burst check is pacing policy on top. Post-Shutdown behavior lives in EngineGlobalsTests.
[TestFixture]
public class EngineExitTests
{
    private class ModuleQueuesExitInInit : IModule
    {
        public Type[] Dependencies
        {
            get { return Type.EmptyTypes; }
        }

        public void Initialize()
        {
            Engine.QueueExit();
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

    private class ModuleTickCounter : IModule
    {
        public int Ticks;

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
            Ticks += 1;
        }
    }

    [Test]
    public void ExitQueuedDefaultsFalseAndQueueExitSetsIt()
    {
        using EngineScope scope = new EngineScope();
        Assert.That(Engine.ExitQueued, Is.False);
        Engine.QueueExit();
        Assert.That(Engine.ExitQueued, Is.True);
        // Idempotent.
        Engine.QueueExit();
        Assert.That(Engine.ExitQueued, Is.True);
    }

    [Test]
    public void QueueExitIsLegalPreReady()
    {
        // The flag is just a flag, Ready or not.
        using EngineScope scope = new EngineScope();
        Assert.That(Engine.IsReady, Is.False);
        Engine.QueueExit();
        Assert.That(Engine.ExitQueued, Is.True);
    }

    [Test]
    public void QueueExitFromModuleInitializeWorks()
    {
        // A module queues exit from its own Initialize; init still completes.
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleQueuesExitInInit() });
        Engine.PumpEvents();
        Assert.That(Engine.ExitQueued, Is.True);
        Assert.That(Engine.IsReady, Is.True);
    }

    [Test]
    public void TickingPastExitQueuedStillRunsModulesAndCounts()
    {
        ModuleTickCounter module = new ModuleTickCounter();
        using EngineScope scope = new EngineScope(modules: new IModule[] { module });
        Engine.PumpEvents();
        Engine.QueueExit();
        Engine.Tick(0.016);
        Engine.Tick(0.016);
        // Honoring the flag is host policy, so ticking past it works.
        Assert.That(module.Ticks, Is.EqualTo(2));
        Assert.That(Engine.TickCount, Is.EqualTo(2));
    }
}
