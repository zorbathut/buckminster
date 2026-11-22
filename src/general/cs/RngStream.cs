using System;

namespace Buckminster;

// Seeded PRNG stream: PCG32-setseq (O'Neill's pcg32; the stream id selects the increment). Pure 64-bit integer math, so outputs are identical on every target including wasm. State and StreamId are readable so an owner can hash or compare a stream. Seeds come from the caller; OS entropy never touches this type.
public sealed class RngStream
{
    private const ulong Multiplier = 6364136223846793005;

    private ulong state;
    private readonly ulong increment;

    // Same (State, StreamId) means same future draws.
    public ulong State
    {
        get { return state; }
    }

    // Only the low 63 bits of the constructor's streamId are significant: the increment is (streamId << 1) | 1, so bit 63 is shifted out and ids differing only there are one stream, read back as one id.
    public ulong StreamId
    {
        get { return increment >> 1; }
    }

    public RngStream(ulong seed, ulong streamId)
    {
        // The reference's pcg32_srandom: the increment must be odd for a full-period LCG, and two advances fold the seed in so nearby seeds don't produce nearby states.
        increment = (streamId << 1) | 1;
        state = 0;
        Step();
        state += seed;
        Step();
    }

    // 32 uniformly random bits, xorshift-rotated from the state before the advance.
    public uint NextUInt32()
    {
        ulong oldState = state;
        Step();
        uint xorShifted = (uint)(((oldState >> 18) ^ oldState) >> 27);
        int rotation = (int)(oldState >> 59);
        return (xorShifted >> rotation) | (xorShifted << ((-rotation) & 31));
    }

    // High word first; changing draw order is a determinism event.
    public ulong NextUInt64()
    {
        ulong high = NextUInt32();
        ulong low = NextUInt32();
        return (high << 32) | low;
    }

    // [0, 1), with the double mantissa's full 53 bits of precision.
    public double NextDouble()
    {
        return (NextUInt64() >> 11) * (1.0 / (1ul << 53));
    }

    private void Step()
    {
        state = state * Multiplier + increment;
    }
}
