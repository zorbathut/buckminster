using Buckminster.Os.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// Id-drift canary: the live native library re-derives each generated BuckminsterTypeId, so a stale native build or hash drift fails here instead of mis-routing events. The identity strings are spelled out by hand on purpose: they are the cross-language contract.
[TestFixture]
public class WindowingEventTypeIdTests
{
    [Test]
    public void GeneratedTypeIdsMatchTheNativeHash()
    {
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventWindowResized"), Is.EqualTo(EventWindowResized.BuckminsterTypeId));
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventWindowSafeAreaChanged"), Is.EqualTo(EventWindowSafeAreaChanged.BuckminsterTypeId));
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventWindowCloseRequested"), Is.EqualTo(EventWindowCloseRequested.BuckminsterTypeId));
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventWindowBackRequested"), Is.EqualTo(EventWindowBackRequested.BuckminsterTypeId));
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventWindowLost"), Is.EqualTo(EventWindowLost.BuckminsterTypeId));
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventWindowFocusChanged"), Is.EqualTo(EventWindowFocusChanged.BuckminsterTypeId));
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventKey"), Is.EqualTo(EventKey.BuckminsterTypeId));
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventMouseMoved"), Is.EqualTo(EventMouseMoved.BuckminsterTypeId));
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventMouseButton"), Is.EqualTo(EventMouseButton.BuckminsterTypeId));
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventMouseWheel"), Is.EqualTo(EventMouseWheel.BuckminsterTypeId));
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventMouseInsideChanged"), Is.EqualTo(EventMouseInsideChanged.BuckminsterTypeId));
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-windowing::EventTouch"), Is.EqualTo(EventTouch.BuckminsterTypeId));
    }
}
