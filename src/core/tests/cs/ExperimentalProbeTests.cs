using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Buckminster;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// Core's experimental Probe feature, the gate's permanent probe: a hand-tagged class and a Rust-declared member (core/rust/probe.rs), both carrying the feature's diagnostic ID. Test builds suppress every feature's ID (src/Generated/ExperimentalFeatures.g.props), so they call both.
[TestFixture]
public class ExperimentalProbeTests
{
    [Test]
    public void TheHandTaggedProbe_CarriesTheFeaturesId()
    {
        Assert.That(ExperimentalProbe.Twice(21), Is.EqualTo(42));
        Assert.That(typeof(ExperimentalProbe).GetCustomAttribute<ExperimentalAttribute>()?.DiagnosticId, Is.EqualTo(CoreFeatures.Probe));
    }

    [Test]
    public void ARustDeclaredExperimentalMember_CarriesTheFeaturesId()
    {
        using Demesne demesne = new Demesne();
        Assert.That(new TestRoot(demesne.Handle).Child.ExperimentalNext(41), Is.EqualTo(42u));
        MethodInfo member = typeof(TestRootChild).GetMethod(nameof(TestRootChild.ExperimentalNext))!;
        Assert.That(member.GetCustomAttribute<ExperimentalAttribute>()?.DiagnosticId, Is.EqualTo(CoreFeatures.Probe));
    }
}
