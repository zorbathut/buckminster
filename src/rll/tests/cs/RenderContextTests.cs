using System.Diagnostics;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Rll;
using NUnit.Framework;

namespace Buckminster.Tests;

// The public face of what RenderInitTests drives through Native.*.
[TestFixture]
[RequiresGpu]
public class RenderContextTests
{
    [Test]
    public async Task ContextReachesReadyAcrossTurns()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = new RenderContext(demesne);
        Assert.That(context.Status, Is.EqualTo(RenderInitStatus.Pending), "readiness is polled state; construction alone must not report ready");
        // The adapter request completes in the first pump at the earliest, and the device request it starts there in a later one; in the browser each needs its own event-loop turn. This is the async init shape the browser forces on every target.
        context.Pump();
        Assert.That(context.Status, Is.EqualTo(RenderInitStatus.Pending), "init is never ready on the first pump");
        Stopwatch clock = Stopwatch.StartNew();
        while (context.Status != RenderInitStatus.Ready)
        {
            Assert.That(clock.Elapsed.TotalSeconds, Is.LessThan(30), "render init never became ready");
            await TestTurn.Next();
            context.Pump();
            Assert.That(context.Status, Is.Not.EqualTo(RenderInitStatus.Failed), "render init reported failure (EngineScope reports the provider's record)");
        }
        // Ready is stable across further pumps.
        context.Pump();
        Assert.That(context.Status, Is.EqualTo(RenderInitStatus.Ready));
    }
}
