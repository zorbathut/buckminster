using Buckminster.Input.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// Id-drift canary: the live native library re-derives each generated BuckminsterTypeId, so a stale native build or hash drift fails here instead of mis-routing events. The identity strings are spelled out by hand on purpose: they are the cross-language contract.
[TestFixture]
public class InputEventTypeIdTests
{
    [Test]
    public void GeneratedTypeIdsMatchTheNativeHash()
    {
        Assert.That(Buckminster.Ffi.Native.TestEventTypeId("buckminster-input::EventKey"), Is.EqualTo(EventKey.BuckminsterTypeId));
    }
}
