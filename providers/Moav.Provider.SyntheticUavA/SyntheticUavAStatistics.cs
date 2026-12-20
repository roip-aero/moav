namespace Moav.Provider.SyntheticUavA;

/// <summary>Synthetic production counters across all sessions of one provider instance.</summary>
/// <param name="Emitted">Reports generated and buffered for the reader. None of them is ever discarded while running.</param>
/// <param name="Deferred">Entity samples skipped because the reader was slow and the buffer was full (backpressure).</param>
public sealed record SyntheticUavAStatistics(long Emitted, long Deferred)
{
    /// <summary>Sampling attempts: <see cref="Emitted"/> plus <see cref="Deferred"/>.</summary>
    public long Attempted => Emitted + Deferred;
}
