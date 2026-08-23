using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Buckminster.Tests;

// Engine.Render's fan-out contract: IModuleRender is opt-in (rendering is order-critical, so no universal hook), implementors run in boot-list registration order, non-implementors are untouched, and pre-Ready runs nothing (mirroring Tick's gate -- no module's Initialize has run yet).
[TestFixture]
public class EngineRenderTests
{
    private class ModulePlain : IModule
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

    private class ModuleRenderJournal : IModule, IModuleRender
    {
        private readonly List<string> journal;
        private readonly string name;

        public ModuleRenderJournal(List<string> journal, string name)
        {
            this.journal = journal;
            this.name = name;
        }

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

        public void Render()
        {
            journal.Add($"render:{name}");
        }
    }

    // Distinct concrete type for the ordering test (the registry rejects duplicate types).
    private class ModuleRenderJournalSecond : IModule, IModuleRender
    {
        private readonly ModuleRenderJournal inner;

        public ModuleRenderJournalSecond(List<string> journal, string name)
        {
            inner = new ModuleRenderJournal(journal, name);
        }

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

        public void Render()
        {
            inner.Render();
        }
    }

    [Test]
    public void RenderFansOutToImplementorsInRegistrationOrder()
    {
        List<string> journal = new List<string>();
        // A non-implementor between the two implementors: it must be skipped without disturbing the order.
        IModule[] modules = new IModule[]
        {
            new ModuleRenderJournal(journal, "first"),
            new ModulePlain(),
            new ModuleRenderJournalSecond(journal, "second"),
        };
        using EngineScope scope = new EngineScope(modules: modules);
        Engine.PumpEvents();
        Engine.Render();
        Assert.That(journal, Is.EqualTo(new[] { "render:first", "render:second" }));
    }

    [Test]
    public void RenderBeforeReadyRunsNothing()
    {
        List<string> journal = new List<string>();
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleRenderJournal(journal, "only") });
        // No PumpEvents yet: the engine is initialized but not Ready, and no module's Initialize has run.
        Engine.Render();
        Assert.That(journal, Is.Empty);
        Engine.PumpEvents();
        Engine.Render();
        Assert.That(journal, Is.EqualTo(new[] { "render:only" }));
    }
}
