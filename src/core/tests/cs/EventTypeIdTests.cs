using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The id-drift canary: every generated BuckminsterTypeId constant is re-derived by the LIVE native library (buckminster_test_event_type_id hashes the identity string at runtime), so a stale native build or a hash-algorithm drift fails here on every cell instead of silently mis-routing events. The identity strings are spelled out by hand on purpose -- they ARE the cross-language contract ("<package>::<TypeName>", package hyphens kept).
[TestFixture]
public class EventTypeIdTests
{
    [Test]
    public void GeneratedTypeIdsMatchTheNativeHash()
    {
        Assert.That(Native.TestEventTypeId("buckminster-core::EventWindowResized"), Is.EqualTo(EventWindowResized.BuckminsterTypeId));
        Assert.That(Native.TestEventTypeId("buckminster-core::EventWindowCloseRequested"), Is.EqualTo(EventWindowCloseRequested.BuckminsterTypeId));
        Assert.That(Native.TestEventTypeId("buckminster-core::EventWindowFocusChanged"), Is.EqualTo(EventWindowFocusChanged.BuckminsterTypeId));
        Assert.That(Native.TestEventTypeId("buckminster-core::EventKey"), Is.EqualTo(EventKey.BuckminsterTypeId));
    }

    [Test]
    public void TypeIdsAreDistinct()
    {
        ulong[] ids = { EventWindowResized.BuckminsterTypeId, EventWindowCloseRequested.BuckminsterTypeId, EventWindowFocusChanged.BuckminsterTypeId, EventKey.BuckminsterTypeId };
        Assert.That(ids, Is.Unique);
    }
}
