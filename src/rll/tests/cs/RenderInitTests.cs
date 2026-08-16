using Buckminster;
using NUnit.Framework;
using RllNative = Buckminster.Rll.Ffi.Native;

namespace Buckminster.Tests;

// The RLL's async init shape through the generated C# bindings: Create kicks off the requests, pumping advances them, readiness is per-demesne polled state. This is the drive shape the golden tests (M6 item 3) build on. Internal-only surface by design until item 4; the Demesne.Handle accessor is the IVT-scoped bridge.
[TestFixture]
public class RenderInitTests
{
    [Test]
    public void InitReachesReadyWithinBoundedPumps()
    {
        using Demesne demesne = new Demesne();
        RllNative.RenderInitStart(demesne.Handle);
        int pumps = 0;
        while (true)
        {
            (bool ready, bool failed) = RllNative.RenderPump(demesne.Handle);
            Assert.That(failed, Is.False, "render init reported failure (these tests run engine-less, so the diagnostic record was dropped; rerun under an initialized engine to capture it)");
            if (ready)
            {
                break;
            }
            pumps += 1;
            Assert.That(pumps, Is.LessThan(1000), "render init never became ready");
        }
    }

    [Test]
    public void PumpWithoutInitReportsFailedNotException()
    {
        using Demesne demesne = new Demesne();
        // The fail-soft convention's C#-visible face: misuse is a log record plus queryable state, never an exception from the generated layer.
        (bool ready, bool failed) = RllNative.RenderPump(demesne.Handle);
        Assert.That(ready, Is.False);
        Assert.That(failed, Is.True);
    }
}
