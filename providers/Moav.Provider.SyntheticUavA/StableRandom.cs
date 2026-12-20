using System.Text;

namespace Moav.Provider.SyntheticUavA;

/// <summary>
/// SplitMix64 pseudo-random stream. Unlike <see cref="Random"/> and <see cref="string.GetHashCode()"/>, its output is fixed by
/// its algorithm, so sequences are identical across processes, runtimes and machines.
/// </summary>
internal sealed class StableRandom
{
    private ulong state;

    private StableRandom(ulong state) => this.state = state;

    /// <summary>Creates the stream for <paramref name="generatorId"/> under <paramref name="seed"/>.</summary>
    public static StableRandom ForGenerator(int seed, string generatorId) =>
        new(Fnv1a64(generatorId) ^ unchecked((ulong)(uint)seed * 0x9E3779B97F4A7C15UL));

    /// <summary>FNV-1a 64-bit hash of the UTF-8 bytes of <paramref name="value"/>.</summary>
    public static ulong Fnv1a64(string value)
    {
        var hash = 0xCBF29CE484222325UL;
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            hash = unchecked((hash ^ b) * 0x100000001B3UL);
        }

        return hash;
    }

    public ulong NextUInt64()
    {
        var z = unchecked(state += 0x9E3779B97F4A7C15UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        return z ^ (z >> 31);
    }

    /// <summary>Integer in [0, <paramref name="exclusiveMax"/>).</summary>
    public int NextInt(int exclusiveMax) => (int)((NextUInt64() >> 1) % (ulong)exclusiveMax);

    /// <summary>Double in [0, 1).</summary>
    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));
}
