using System;
using System.Threading.Tasks;
using NUnit.Framework;

[assembly: Parallelizable(ParallelScope.All)]

namespace Buckminster.Tests;

// Engine code that needs no engine running, from tests that run at once.
[TestFixture]
public class NoEngineTests
{
    [Test]
    public void ALockoutHoldsItsOwnThreadAlone([Range(1, 20)] int copy)
    {
        using (SimLockout.Enter())
        {
            Assert.That(SimLockout.IsHeld, Is.True);
            Assert.That(Task.Factory.StartNew(() => SimLockout.IsHeld, TaskCreationOptions.LongRunning).Result, Is.False);
        }
        Assert.That(SimLockout.IsHeld, Is.False);
    }

    // Logging is the exception: with no engine there is no sink, so it throws, at any level.
    [Test]
    public void LoggingThrows()
    {
        Assert.Throws<InvalidOperationException>(() => Log.Info("[no engine]"));
    }
}
