using System;
using System.Threading.Tasks;
using Buckminster;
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
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        WindowingHarness harness = new WindowingHarness();
        Window window = harness.ModuleWindow.CreateWindow("surface test", 64, 64);
        RenderContext context = new RenderContext(demesne);
        Assert.Throws<InvalidOperationException>(() => context.CreateSurface(window));
    }

    [Test]
    public async Task CreateSurface_PlatformWithoutSurfaces_ReturnsNullAndLogs()
    {
        using EngineScope scope = new EngineScope();
        scope.Expect(LogLevel.Error, record => record.Category == "cs");
        using Demesne demesne = new Demesne();
        WindowingHarness harness = new WindowingHarness();
        Window window = harness.ModuleWindow.CreateWindow("surface test", 64, 64);
        RenderContext context = await RenderTest.ReadyContext(demesne);
        Assert.That(context.CreateSurface(window), Is.Null);
    }
}
