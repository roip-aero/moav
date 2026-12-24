using System.Text;

namespace Moav.Simulation;

/// <summary>
/// SplitMix64 stream derived from a source seed and a stable ID. Unlike <see cref="Random"/> and
/// <see cref="string.GetHashCode()"/>, its output is fixed by the algorithm on every process, runtime and machine.
/// </summary>
internal sealed class StableRandom
{
    private ulong state;

    public StableRandom(long seed, string streamId)
    {
        var hash = 0xCBF29CE484222325UL;
        foreach (var b in Encoding.UTF8.GetBytes(streamId))
        {
            hash = unchecked((hash ^ b) * 0x100000001B3UL);
        }

        state = hash ^ unchecked((ulong)seed * 0x9E3779B97F4A7C15UL);
    }

    /// <summary>Double in [0, 1).</summary>
    public double NextDouble()
    {
        var z = unchecked(state += 0x9E3779B97F4A7C15UL);
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        return ((z ^ (z >> 31)) >> 11) * (1.0 / (1UL << 53));
    }
}
