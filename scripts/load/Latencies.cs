namespace Moav.Load;

internal sealed record Distribution(long Count, double? P50, double? P95, double? P99, double? Max, int SampleEvery, double[] Samples);

/// <summary>
/// Latency values in milliseconds. Percentiles are nearest rank (the value at position ceil(p × n) of the sorted values) over
/// every value, held in 0.1 ms bins up to 60 s. Raw samples are every Nth value, N = <paramref name="sampleEvery"/>.
/// </summary>
internal sealed class Latencies(int sampleEvery = 1)
{
    private const double BinMs = 0.1;
    private const int Bins = 600_000;

    private readonly Lock gate = new();
    private readonly Dictionary<int, long> bins = [];
    private readonly List<double> raw = [];
    private long count;
    private double max;

    public void Add(double ms)
    {
        var bin = (int)Math.Clamp(ms / BinMs, 0, Bins);
        lock (gate)
        {
            bins[bin] = bins.GetValueOrDefault(bin) + 1;
            max = Math.Max(max, ms);
            if (count++ % sampleEvery == 0)
            {
                raw.Add(Math.Round(ms, 3));
            }
        }
    }

    public Distribution Summarize()
    {
        lock (gate)
        {
            var ordered = bins.OrderBy(b => b.Key).ToArray();
            double? At(double percentile)
            {
                if (count == 0)
                {
                    return null;
                }

                var rank = (long)Math.Ceiling(percentile * count);
                long seen = 0;
                foreach (var (bin, size) in ordered)
                {
                    seen += size;
                    if (seen >= rank)
                    {
                        // The upper edge of the bin, so rounding never flatters a result.
                        return Math.Round((bin + 1) * BinMs, 1);
                    }
                }

                return max;
            }

            return new(count, At(.5), At(.95), At(.99), count == 0 ? null : Math.Round(max, 1), sampleEvery, [.. raw]);
        }
    }
}
