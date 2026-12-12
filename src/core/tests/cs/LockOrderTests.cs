using Buckminster;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The Rust lock order (buckminster_core::lock) is checked only where debug assertions are compiled in; a build that lost them would pass every other test, so this one fails it on each host the suite runs on.
[TestFixture]
public class LockOrderTests
{
    [Test]
    public void AnUndeclaredLockOrderIsReportedAndRefused()
    {
        using EngineScope engine = new EngineScope();
        engine.Expect(LogLevel.Error, record => record.Category == "buckminster_core::lock");
        Assert.That(() => Native.LockTestViolate(), Throws.TypeOf<EngineInternalException>().With.Message.Contains("lock order violation"));
    }
}
