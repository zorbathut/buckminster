using System;
using Buckminster;
using NUnit.Framework;

namespace Buckminster.Tests;

// RenderContext.CreateSurface's refusals; the real window path (a platform that presents) is the windowed smoke's, since no test platform owns a native window.
[TestFixture]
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
    public void CreateSurface_PlatformWithoutSurfaces_ReturnsNullAndLogs()
    {
        using EngineScope scope = new EngineScope();
        scope.Expect(LogLevel.Error, record => record.Category == "cs");
        using Demesne demesne = new Demesne();
        WindowingHarness harness = new WindowingHarness();
        Window window = harness.ModuleWindow.CreateWindow("surface test", 64, 64);
        RenderContext context = ReadyContext(demesne);
        Assert.That(context.CreateSurface(window), Is.Null);
    }

    private static RenderContext ReadyContext(Demesne demesne)
    {
        RenderContext context = new RenderContext(demesne);
        for (int pumps = 0; context.Status != RenderInitStatus.Ready; pumps += 1)
        {
            Assert.That(pumps, Is.LessThan(1000), "render init never became ready");
            context.Pump();
            Assert.That(context.Status, Is.Not.EqualTo(RenderInitStatus.Failed), "render init reported failure (EngineScope reports the provider's record)");
        }
        return context;
    }
}
