using System.Diagnostics;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Rll;
using NUnit.Framework;
using RllNative = Buckminster.Rll.Ffi.Native;

namespace Buckminster.Tests;

// The raw layer under RenderContext, through the generated bindings; Demesne.Handle is the bridge (public as DemesneFfi.Handle).
[TestFixture]
[RequiresGpu]
public class RenderInitTests
{
    [Test]
    public async Task InitReachesReadyAcrossTurns()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RllNative.RenderInitStart(demesne.Handle);
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            RenderInitStatus status = RllNative.RenderPump(demesne.Handle);
            Assert.That(status, Is.Not.EqualTo(RenderInitStatus.Failed), "render init reported failure (EngineScope reports the provider's record)");
            if (status == RenderInitStatus.Ready)
            {
                break;
            }
            Assert.That(clock.Elapsed.TotalSeconds, Is.LessThan(30), "render init never became ready");
            await TestTurn.Next();
        }
    }

    [Test]
    public void PumpWithoutInitReportsFailedNotException()
    {
        using EngineScope scope = new EngineScope();
        scope.Expect(LogLevel.Error, record => record.Category == "buckminster_rll::render");
        using Demesne demesne = new Demesne();
        // Misuse is a log record plus queryable state, never an exception.
        Assert.That(RllNative.RenderPump(demesne.Handle), Is.EqualTo(RenderInitStatus.Failed));
    }
}
