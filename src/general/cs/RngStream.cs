using System;

namespace Buckminster;

// Seeded PRNG stream: PCG32-setseq (O'Neill's pcg32; the stream id selects the increment). Pure 64-bit integer math, so outputs are identical on every target including wasm. The state is readable so owners can serialize or snapshot a stream: once determinism and cloning land (see PLAN.md's deferred entries), stream state lives in sim state and clones carry their randomness with them. Seeds come from the caller; OS entropy never touches this type.
public sealed class RngStream
{
    private const ulong Multiplier = 6364136223846793005;

    private ulong state;
    private readonly ulong increment;

    // Same (State, StreamIncrement) means same future draws.
    public ulong State
    {
        get { return state; }
    }

    public ulong StreamIncrement
    {
        get { return increment; }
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
