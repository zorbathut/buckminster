using Buckminster.Host;
using Buckminster.Stage;
using Buckminster.Usergame.FixtureExperimental;
using NUnit.Framework;

[assembly: Buckminster.Tests.EngineScopeAfterEachTest]

namespace Buckminster.Tests;

// The project's library holds no API audience, so naming the host-facing HostHeadlessPlatform here compiles only through what a project's tests are granted on top (ARCHITECTURE.md "API audiences").
[TestFixture]
public class FixtureExperimentalTests
{
    // A headless run as the desktop host boots it: the headless platform, the stage package's module, then the game's.
    [Test]
    public void Headless_BootsAndRunsATick()
    {
        HostHeadlessPlatform platform = new HostHeadlessPlatform();
        using EngineScope scope = new EngineScope(modules: UsergameBoot.BootList(new UsergameFixtureExperimental(), platform.Modules, new IModule[] { new ModuleStage() }));
        scope.IterateWithElapsed(MainLoop.FixedStep);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(Engine.TickCount, Is.EqualTo(1));
    }
}
