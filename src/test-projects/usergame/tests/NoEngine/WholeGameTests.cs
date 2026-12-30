using System;
using Buckminster.Host;
using Buckminster.Input;
using Buckminster.Stage;
using Buckminster.Usergame.Demo;
using NUnit.Framework;

namespace Buckminster.Tests;

// Tests that each run the game on an engine of their own, in the same process as the parallel ones. NUnit runs [NonParallelizable] tests while no other test runs, so each has the process's one engine to itself. On the method as well as the fixture, since neither alone is sure to hold back a parameterized method's cases (CLAUDE.md "Testing (C#, NUnit)").
[TestFixture]
[NonParallelizable]
public class WholeGameTests
{
    [Test]
    [NonParallelizable]
    public void TheGameRuns([Range(1, 2)] int copy)
    {
        HostHeadlessPlatform platform = new HostHeadlessPlatform();
        using EngineScope scope = new EngineScope(modules: UsergameBoot.BootList(new UsergameDemo(), platform.Modules, new IModule[] { new ModuleGamepad(), new ModuleStage() }));
        scope.IterateWithElapsed(MainLoop.FixedStep);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(Engine.TickCount, Is.EqualTo(1));
    }
}
