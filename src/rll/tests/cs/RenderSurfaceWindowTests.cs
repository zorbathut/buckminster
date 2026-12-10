using System;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Os;
using Buckminster.Rll;
using NUnit.Framework;

namespace Buckminster.Tests;

// RenderContext.CreateSurface's refusals; the real window path (a platform that presents) is the windowed smoke's, since no test platform owns a native window.
[TestFixture]
[RequiresGpu]
public class RenderSurfaceWindowTests
{
    [Test]
    public void CreateSurface_BeforeReady_Throws()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        using Demesne demesne = new Demesne();
        Window window = harness.ModuleWindow.CreateWindow("surface test", 64, 64, WindowSizeUnit.Physical);
        RenderContext context = new RenderContext(demesne);
        Assert.Throws<InvalidOperationException>(() => context.CreateSurface(window));
    }

    [Test]
    public async Task CreateSurface_PlatformWithoutSurfaces_ReturnsNullAndLogs()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        scope.Expect(LogLevel.Error, record => record.Category == "cs");
        using Demesne demesne = new Demesne();
        Window window = harness.ModuleWindow.CreateWindow("surface test", 64, 64, WindowSizeUnit.Physical);
        RenderContext context = await RenderTest.ReadyContext(demesne);
        Assert.That(context.CreateSurface(window), Is.Null);
    }
}
