using System;
using System.Collections.Generic;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The app's suspension, from the record a host pushes to what the main loop runs.
[TestFixture]
public class LifecycleTests
{
    // Journals what reaches a module, the lifecycle events included.
    private sealed class ModuleJournaling : IModule, IModuleRender
    {
        public readonly List<string> Journal = new List<string>();
        public Action<LifecycleEvent>? OnLifecycle;

        public Type[] Dependencies
        {
            get { return Type.EmptyTypes; }
        }

        public void Initialize()
        {
            Engine.Lifecycle += e =>
            {
                Journal.Add($"{e} (suspended: {Engine.IsSuspended})");
                OnLifecycle?.Invoke(e);
            };
        }

        public void Shutdown()
        {
            Journal.Add("shutdown");
        }

        public void PumpEvents()
        {
            Journal.Add("pump");
        }

        public void Tick(double dt)
        {
            Journal.Add("tick");
        }

        public void Render()
        {
            Journal.Add("render");
        }
    }

    private const string Suspended = "Suspended (suspended: True)";
    private const string Resumed = "Resumed (suspended: False)";

    private readonly record struct App(EngineScope Scope, ModuleEventSourceFake Source, ModuleJournaling Module) : IDisposable
    {
        // Booted past its init iterate, with the journaling module after the dispatcher.
        public static App Boot()
        {
            ModuleEventSourceFake source = new ModuleEventSourceFake();
            ModuleJournaling module = new ModuleJournaling();
            EngineScope scope = new EngineScope(modules: new IModule[] { source, new ModuleEvents(), module });
            MainLoop.IterateWithElapsed(0.0);
            module.Journal.Clear();
            return new App(scope, source, module);
        }

        public void Push(LifecycleEvent e)
        {
            Source.Push(new EventLifecycle { Event = e });
        }

        public void Dispose()
        {
            Scope.Dispose();
        }
    }

    [Test]
    public void TheIterateThatSuspends_AndAnyWhileSuspended_OnlyPump()
    {
        using App app = App.Boot();
        MainLoop.IterateWithElapsed(MainLoop.FixedStep);
        app.Push(LifecycleEvent.Suspended);
        MainLoop.IterateWithElapsed(MainLoop.FixedStep);
        MainLoop.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(app.Module.Journal, Is.EqualTo(new[] { "pump", "tick", "render", Suspended, "pump", "pump" }));
        Assert.That(Engine.IsSuspended, Is.True);
    }

    [Test]
    public void Resuming_DropsTheTimeAwayAndKeepsWhatWasCarried()
    {
        using App app = App.Boot();
        // Half a step carried into the suspension.
        MainLoop.IterateWithElapsed(MainLoop.FixedStep * 0.5);
        app.Push(LifecycleEvent.Suspended);
        MainLoop.IterateWithElapsed(MainLoop.FixedStep * 3.0);
        app.Push(LifecycleEvent.Resumed);
        app.Module.Journal.Clear();
        MainLoop.IterateWithElapsed(1000.0);
        Assert.That(app.Module.Journal, Is.EqualTo(new[] { Resumed, "pump", "render" }));
        MainLoop.IterateWithElapsed(MainLoop.FixedStep * 0.6);
        Assert.That(Engine.TickCount, Is.EqualTo(1));
    }

    // A host whose suspending frame came too late to run by itself.
    [Test]
    public void ASuspensionDeliveredWithItsResume_StillDropsTheTimeAway()
    {
        using App app = App.Boot();
        app.Push(LifecycleEvent.Suspended);
        app.Push(LifecycleEvent.Resumed);
        MainLoop.IterateWithElapsed(1000.0);
        Assert.That(app.Module.Journal, Is.EqualTo(new[] { Suspended, Resumed, "pump", "render" }));
    }

    [Test]
    public void ShuttingDownWhileSuspended_RaisesNoResume()
    {
        App app = App.Boot();
        app.Push(LifecycleEvent.Suspended);
        MainLoop.IterateWithElapsed(0.0);
        app.Dispose();
        Assert.That(app.Module.Journal, Is.EqualTo(new[] { Suspended, "pump", "shutdown" }));
    }

    [Test]
    public void ARepeatedReport_IsIgnoredWithAnError()
    {
        using App app = App.Boot();
        app.Scope.Expect(LogLevel.Error, record => record.File.EndsWith("Engine.cs", StringComparison.Ordinal));
        app.Push(LifecycleEvent.Suspended);
        app.Push(LifecycleEvent.Suspended);
        MainLoop.IterateWithElapsed(0.0);
        Assert.That(app.Module.Journal, Is.EqualTo(new[] { Suspended, "pump" }));
    }

    // An app that left the screen as it started: the one frame its host runs is also the one that initializes.
    [Test]
    public void ASuspensionBeforeTheFirstFrame_IsDeliveredByIt()
    {
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleJournaling module = new ModuleJournaling();
        using EngineScope scope = new EngineScope(modules: new IModule[] { source, new ModuleEvents(), module });
        source.Push(new EventLifecycle { Event = LifecycleEvent.Suspended });
        MainLoop.IterateWithElapsed(0.0);
        Assert.That(module.Journal, Is.EqualTo(new[] { Suspended, "pump" }));
        source.Push(new EventLifecycle { Event = LifecycleEvent.Resumed });
        MainLoop.IterateWithElapsed(1000.0);
        Assert.That(module.Journal, Is.EqualTo(new[] { Suspended, "pump", Resumed, "pump", "render" }));
    }

    [Test]
    public void AThrowingHandler_KeepsNoOtherFromSaving()
    {
        using App app = App.Boot();
        app.Module.OnLifecycle = e => throw new InvalidOperationException("deliberate");
        bool saved = false;
        Engine.Lifecycle += e => saved = true;
        app.Push(LifecycleEvent.Suspended);
        Assert.Throws<InvalidOperationException>(() => MainLoop.IterateWithElapsed(0.0));
        Assert.That(saved, Is.True);
    }

    [Test]
    public void AnInternalFaultInAHandler_LatchesTheEngine_WhateverElseThrew()
    {
        using App app = App.Boot();
        app.Scope.Expect(LogLevel.Error, record => record.Message.Contains("ordinary", StringComparison.Ordinal));
        app.Module.OnLifecycle = e => throw new InvalidOperationException("ordinary");
        Engine.Lifecycle += e => throw new EngineInternalException("internal");
        app.Push(LifecycleEvent.Suspended);
        Assert.Throws<EngineInternalException>(() => MainLoop.IterateWithElapsed(0.0));
        Assert.Throws<EngineInternalException>(Engine.PumpEvents, "latched");
    }

    // The live native library derives the id again, so a stale build or hash drift fails here instead of dropping suspensions.
    [Test]
    public void TheRecordsTypeId_IsTheNativeHash()
    {
        Assert.That(Native.TestEventTypeId("buckminster-core::EventLifecycle"), Is.EqualTo(EventLifecycle.BuckminsterTypeId));
    }

    // Quitting from the handler is seen by the host's loop, which shuts down with no further tick.
    [Test]
    public void ExitQueuedWhileSuspending_IsKept()
    {
        using App app = App.Boot();
        app.Module.OnLifecycle = e => Engine.QueueExit();
        app.Push(LifecycleEvent.Suspended);
        MainLoop.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(Engine.ExitQueued, Is.True);
        Assert.That(Engine.TickCount, Is.Zero);
    }
}
