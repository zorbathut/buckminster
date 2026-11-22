using NUnit.Framework;

namespace Buckminster.Tests;

// Seed 42, stream 54 is the sequence O'Neill's pcg32-demo prints, so these constants are external truth, not self-blessed; matching them on every target is the PRNG's cross-target determinism check.
[TestFixture]
public class RngStreamTests
{
    [Test]
    public void MatchesThePcg32ReferenceSequence()
    {
        RngStream rng = new RngStream(42, 54);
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
        RngStream a = new RngStream(42, 54);
        RngStream b = new RngStream(42, 54);
        ulong combined = a.NextUInt64();
        uint high = b.NextUInt32();
        uint low = b.NextUInt32();
        // Draw order is part of the determinism contract.
        Assert.That(combined, Is.EqualTo(((ulong)high << 32) | low));
    }

    [Test]
    public void NextDoubleIsInUnitIntervalAndDeterministic()
    {
        RngStream a = new RngStream(1234, 1);
        RngStream b = new RngStream(1234, 1);
        for (int i = 0; i < 100; i++)
        {
            double value = a.NextDouble();
            Assert.That(value, Is.GreaterThanOrEqualTo(0.0));
            Assert.That(value, Is.LessThan(1.0));
            Assert.That(b.NextDouble(), Is.EqualTo(value));
        }
    }

    [Test]
    public void DifferentStreamIdsDiverge()
    {
        RngStream a = new RngStream(42, 1);
        RngStream b = new RngStream(42, 2);
        // The setseq increment must actually separate same-seed streams.
        Assert.That(a.NextUInt32(), Is.Not.EqualTo(b.NextUInt32()));
    }

    [Test]
    public void StateIsReadableAndDrawsMutateIt()
    {
        RngStream a = new RngStream(7, 9);
        RngStream b = new RngStream(7, 9);
        Assert.That(a.State, Is.EqualTo(b.State));
        Assert.That(a.StreamId, Is.EqualTo(b.StreamId));
        a.NextUInt32();
        // Drawing mutates the readable state, so an owner hashing the stream catches PRNG misuse (PLAN.md: stream state is sim state).
        Assert.That(a.State, Is.Not.EqualTo(b.State));
        Assert.That(a.StreamId, Is.EqualTo(b.StreamId));
    }

    [Test]
    public void StreamIdReadsBackTheLow63Bits()
    {
        RngStream plain = new RngStream(42, 54);
        RngStream highBit = new RngStream(42, 54 | (1ul << 63));
        Assert.That(plain.StreamId, Is.EqualTo(54ul));
        Assert.That(new RngStream(42, ulong.MaxValue).StreamId, Is.EqualTo(ulong.MaxValue >> 1));
        // Bit 63 doesn't reach the increment, so ids differing only there are one stream and read back as one id.
        Assert.That(highBit.StreamId, Is.EqualTo(plain.StreamId));
        Assert.That(highBit.State, Is.EqualTo(plain.State));
        Assert.That(highBit.NextUInt32(), Is.EqualTo(plain.NextUInt32()));
    }
}
