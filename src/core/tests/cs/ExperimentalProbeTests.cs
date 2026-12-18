using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Buckminster;
using NUnit.Framework;

namespace Buckminster.Tests;

// Core's experimental Probe feature, the gate's permanent probe, carrying the feature's diagnostic ID. Test builds suppress every feature's ID (src/ExperimentalFeatures.g.props), so they call it.
[TestFixture]
public class ExperimentalProbeTests
{
    [Test]
    public void TheHandTaggedProbe_CarriesTheFeaturesId()
    {
        Assert.That(ExperimentalProbe.Twice(21), Is.EqualTo(42));
        Assert.That(typeof(ExperimentalProbe).GetCustomAttribute<ExperimentalAttribute>()?.DiagnosticId, Is.EqualTo(CoreFeatures.Probe));
    }
}
