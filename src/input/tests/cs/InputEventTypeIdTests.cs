using Buckminster.Input.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The id-drift canary for the input event types: each generated BuckminsterTypeId constant is re-derived by the LIVE native library, so a stale native build or a hash-algorithm drift fails here on every cell instead of silently mis-routing events. The identity strings are spelled out by hand on purpose -- they ARE the cross-language contract.
[TestFixture]
public class InputEventTypeIdTests
{
    [Test]
    public void GeneratedTypeIdsMatchTheNativeHash()
    {
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-input::EventKey"), Is.EqualTo(EventKey.BuckminsterTypeId));
    }
}
