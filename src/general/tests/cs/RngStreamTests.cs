using NUnit.Framework;

namespace Buckminster.Tests;

// RngStream's fixed increment is pcg32-demo's stream 54, so seed 42 reproduces the sequence O'Neill's pcg32-demo prints: these constants are external truth, not self-blessed, and matching them on every target is the PRNG's cross-target determinism check.
[TestFixture]
public class RngStreamTests
{
    [Test]
    public void MatchesThePcg32ReferenceSequence()
    {
        RngStream rng = new RngStream(42);
        // First five outputs of pcg32_srandom(42, 54).
        Assert.That(rng.NextUInt32(), Is.EqualTo(0xa15c02b7));
        Assert.That(rng.NextUInt32(), Is.EqualTo(0x7b47f409));
        Assert.That(rng.NextUInt32(), Is.EqualTo(0xba1d3330));
        Assert.That(rng.NextUInt32(), Is.EqualTo(0x83d2f293));
        Assert.That(rng.NextUInt32(), Is.EqualTo(0xbfa4784b));
    }

    [Test]
    public void NextUInt64IsHighWordFirst()
    {
        RngStream a = new RngStream(42);
        RngStream b = new RngStream(42);
        ulong combined = a.NextUInt64();
        uint high = b.NextUInt32();
        uint low = b.NextUInt32();
        // Draw order is part of the determinism contract.
        Assert.That(combined, Is.EqualTo(((ulong)high << 32) | low));
    }

    [Test]
    public void NextDoubleIsInUnitIntervalAndDeterministic()
    {
        RngStream a = new RngStream(1234);
        RngStream b = new RngStream(1234);
        for (int i = 0; i < 100; i++)
        {
            double value = a.NextDouble();
            Assert.That(value, Is.GreaterThanOrEqualTo(0.0));
            Assert.That(value, Is.LessThan(1.0));
            Assert.That(b.NextDouble(), Is.EqualTo(value));
        }
    }

    [Test]
    public void StateIsReadableAndDrawsMutateIt()
    {
        RngStream a = new RngStream(7);
        RngStream b = new RngStream(7);
        Assert.That(a.State, Is.EqualTo(b.State));
        a.NextUInt32();
        // Drawing mutates the readable state, so an owner hashing the stream catches PRNG misuse (PLAN.md: stream state is sim state).
        Assert.That(a.State, Is.Not.EqualTo(b.State));
    }

    [Test]
    public void FromState_ContinuesTheSequence()
    {
        RngStream original = new RngStream(99);
        original.NextUInt64();
        RngStream restored = RngStream.FromState(original.State);
        Assert.That(restored.State, Is.EqualTo(original.State));
        for (int i = 0; i < 10; i++)
        {
            Assert.That(restored.NextUInt32(), Is.EqualTo(original.NextUInt32()));
        }
    }
}
