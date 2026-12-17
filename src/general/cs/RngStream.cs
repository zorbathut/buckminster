namespace Buckminster;

// Seeded PRNG stream: O'Neill's pcg32 on one fixed stream, so the seed alone picks the sequence. Pure 64-bit integer math, so outputs are identical on every target including wasm. State is readable so an owner can hash or compare a stream. Seeds come from the caller; OS entropy never touches this type.
public sealed class RngStream
{
    private const ulong Multiplier = 6364136223846793005;

    // pcg32-demo's stream 54, so the reference's printed sequence pins this type; it must stay odd, or the LCG loses its full period. Changing it changes every sequence, so it is a determinism event. PCG's selectable streams aren't exposed because related stream ids give correlated output; related raw seeds (base + i) are just as correlated on one LCG, so independent streams need seeds put through a mixing hash such as SplitMix64 (a derived-seed split, when a consumer needs one).
    private const ulong Increment = (54ul << 1) | 1;

    private ulong state;

    // Same State means same future draws.
    public ulong State
    {
        get { return state; }
    }

    public RngStream(ulong seed)
    {
        // The reference's pcg32_srandom: two advances fold the seed in so nearby seeds don't produce nearby states.
        state = 0;
        Step();
        state += seed;
        Step();
    }

    // The stream whose State is state: it continues the sequence of the stream that state was read from. Any ulong is a state, so recording State is how an owner keeps a stream as sim state.
    public static RngStream FromState(ulong state)
    {
        RngStream stream = new RngStream(0);
        stream.state = state;
        return stream;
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
        state = state * Multiplier + Increment;
    }
}
