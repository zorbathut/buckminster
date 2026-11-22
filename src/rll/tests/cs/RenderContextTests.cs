using Buckminster;
using NUnit.Framework;

namespace Buckminster.Tests;

// The public face of what RenderInitTests drives through Native.*.
[TestFixture]
public class RenderContextTests
{
    [Test]
    public void ContextReachesReadyWithinBoundedPumps()
    {
        using Demesne demesne = new Demesne();
        RenderContext context = new RenderContext(demesne);
        Assert.That(context.IsReady, Is.False, "readiness is polled state; construction alone must not report ready");
        int pumps = 0;
        while (!context.IsReady)
        {
            context.Pump();
            Assert.That(context.IsFailed, Is.False, "render init reported failure (these tests run engine-less, so the diagnostic record was dropped; rerun under an initialized engine to capture it)");
            pumps += 1;
            Assert.That(pumps, Is.LessThan(1000), "render init never became ready");
        }
        // Ready is stable across further pumps.
        context.Pump();
        Assert.That(context.IsReady, Is.True);
        Assert.That(context.IsFailed, Is.False);
    }
}
