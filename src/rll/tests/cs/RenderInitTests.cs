using Buckminster;
using NUnit.Framework;
using RllNative = Buckminster.Rll.Ffi.Native;

namespace Buckminster.Tests;

// The raw layer under RenderContext, through the generated bindings; Demesne.Handle is the IVT-scoped bridge.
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
            RenderInitStatus status = RllNative.RenderPump(demesne.Handle);
            Assert.That(status, Is.Not.EqualTo(RenderInitStatus.Failed), "render init reported failure (these tests run engine-less, so the diagnostic record was dropped; rerun under an initialized engine to capture it)");
            if (status == RenderInitStatus.Ready)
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
        // Misuse is a log record plus queryable state, never an exception.
        Assert.That(RllNative.RenderPump(demesne.Handle), Is.EqualTo(RenderInitStatus.Failed));
    }
}
