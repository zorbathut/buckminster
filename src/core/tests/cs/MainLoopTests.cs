using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Buckminster.Tests;

// MainLoop's fixed-step pacing, through IterateWithElapsed because wall-clock in tests is banned.
[TestFixture]
public class MainLoopTests
{
    private static readonly EngineConfig Config = new EngineConfig { LogLevelMax = LogLevelFilter.Trace, LogBufferCapacity = 1024, LogStderrLevelMax = LogLevelFilter.Off };

    [TearDown]
    public void TearDown()
    {
        // Manual cycles, since pacing needs precise control of when Ready latches; this keeps a mid-cycle failure from cascading.
        Engine.Shutdown();
    }

    private class ModuleCounter : IModule
    {
        public int Ticks;
        public int Pumps;
        public readonly List<double> Dts = new List<double>();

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
            Pumps += 1;
        }

        public void Tick(double dt)
        {
            Ticks += 1;
            Dts.Add(dt);
        }
    }

    private class ModuleQueuesExitOnFirstTick : IModule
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
            Engine.QueueExit();
        }
    }

    [Test]
    public void PreReadyElapsedIsDiscardedAndAccumulationIsFixedStep()
    {
        ModuleCounter module = new ModuleCounter();
        Engine.Initialize(Config, record => { }, new IModule[] { module });
        double step = MainLoop.FixedStep;
        // The first iterate latches Ready; its elapsed is init time, so a huge value must produce zero ticks.
        MainLoop.IterateWithElapsed(step * 1000.0);
        Assert.That(Engine.IsReady, Is.True);
        Assert.That(module.Ticks, Is.Zero);
        // 2.5 steps of elapsed: two ticks, half a step carried.
        MainLoop.IterateWithElapsed(step * 2.5);
        Assert.That(module.Ticks, Is.EqualTo(2));
        // 0.6 more: the carried 0.5 pushes it over one step.
        MainLoop.IterateWithElapsed(step * 0.6);
        Assert.That(module.Ticks, Is.EqualTo(3));
        // Under threshold: no tick.
        MainLoop.IterateWithElapsed(step * 0.05);
        Assert.That(module.Ticks, Is.EqualTo(3));
        Assert.That(Engine.TickCount, Is.EqualTo(3));
        // Every tick got the fixed step, never the raw elapsed.
        Assert.That(module.Dts, Is.All.EqualTo(step));
        Engine.Shutdown();
    }

    [Test]
    public void FixedStepRejectsNonpositiveValues()
    {
        Engine.Initialize(Config, record => { }, Array.Empty<IModule>());
        Assert.Throws<ArgumentOutOfRangeException>(() => MainLoop.FixedStep = 0.0);
        Assert.Throws<ArgumentOutOfRangeException>(() => MainLoop.FixedStep = -1.0);
        Engine.Shutdown();
    }

    [Test]
    public void StepClampBoundsASingleIterateAndDropsTheExcess()
    {
        ModuleCounter module = new ModuleCounter();
        Engine.Initialize(Config, record => { }, new IModule[] { module });
        MainLoop.IterateWithElapsed(0.0);
        // A giant stall runs at most MaxStepsPerIterate ticks, and the excess is dropped, not carried.
        MainLoop.IterateWithElapsed(MainLoop.FixedStep * 100.0);
        Assert.That(module.Ticks, Is.EqualTo(MainLoop.MaxStepsPerIterate));
        MainLoop.IterateWithElapsed(MainLoop.FixedStep * 0.9);
        Assert.That(module.Ticks, Is.EqualTo(MainLoop.MaxStepsPerIterate));
        Engine.Shutdown();
    }

    [Test]
    public void ExitQueuedStopsTheBurstMidIterate()
    {
        // Queuing exit during a tick ends the burst there, so a stall around the exit tick can't add ticks past it.
        ModuleQueuesExitOnFirstTick module = new ModuleQueuesExitOnFirstTick();
        Engine.Initialize(Config, record => { }, new IModule[] { module });
        MainLoop.IterateWithElapsed(0.0);
        MainLoop.IterateWithElapsed(MainLoop.FixedStep * 3.0);
        Assert.That(module.Ticks, Is.EqualTo(1));
        Assert.That(Engine.TickCount, Is.EqualTo(1));
        Engine.Shutdown();
    }

    [Test]
    public void PreReadyIterateRunsTheInitPumpOnly()
    {
        ModuleCounter module = new ModuleCounter();
        Engine.Initialize(Config, record => { }, new IModule[] { module });
        // The init pump runs no module pumps; post-Ready iterates run one each.
        MainLoop.IterateWithElapsed(0.0);
        Assert.That(module.Pumps, Is.Zero);
        MainLoop.IterateWithElapsed(0.0);
        Assert.That(module.Pumps, Is.EqualTo(1));
        Engine.Shutdown();
    }
}
