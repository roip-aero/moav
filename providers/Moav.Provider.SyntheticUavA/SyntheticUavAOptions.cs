namespace Moav.Provider.SyntheticUavA;

/// <summary>What <see cref="SyntheticUavAProvider"/> produces.</summary>
public enum SyntheticUavADataset
{
    /// <summary>The <c>a-overview</c> fixture: two entities from hand-written generators.</summary>
    Fixture,

    /// <summary>The declarative dataset <c>synthetic/demo.uav-a/</c> with simulation controls and scenarios.</summary>
    Simulation,
}

/// <summary>Settings for <see cref="SyntheticUavAProvider"/>. Read once when the provider is constructed.</summary>
public sealed class SyntheticUavAOptions
{
    /// <summary>Suggested configuration section for binding.</summary>
    public const string SectionName = "Providers:SyntheticUavA";

    /// <summary>The dataset to produce. Defaults to <see cref="SyntheticUavADataset.Fixture"/>.</summary>
    public SyntheticUavADataset Dataset { get; set; }

    /// <summary>Optional synthetic catalog file supplied by the host.</summary>
    public string? CatalogPath { get; set; }

    /// <summary>Default <see cref="Seed"/>.</summary>
    public const int DefaultSeed = 1;

    /// <summary>Default <see cref="BufferCapacity"/>.</summary>
    public const int DefaultBufferCapacity = 32;

    /// <summary>Largest accepted <see cref="IntervalMs"/> (one hour).</summary>
    public const int MaxIntervalMs = 3_600_000;

    /// <summary>Largest accepted <see cref="BufferCapacity"/>.</summary>
    public const int MaxBufferCapacity = 10_000;

    /// <summary>
    /// Source seed. Each entity derives an independent random stream from this seed and its stable generator ID, so equal
    /// seeds reproduce identical reports for every slot, whatever the reader timing.
    /// </summary>
    public int Seed { get; set; } = DefaultSeed;

    /// <summary>
    /// Production period in milliseconds. Null uses the report's catalog <c>expectedIntervalMs</c> in fixture mode and the
    /// dataset's <c>periodMs</c> in simulation mode (both 1000 ms).
    /// </summary>
    public int? IntervalMs { get; set; }

    /// <summary>
    /// Reports buffered for the reader. When the buffer is full production waits for room (it never skips a slot or drops a
    /// report), so a slow reader slows the source down and source time lags the clock until the reader catches up.
    /// </summary>
    public int BufferCapacity { get; set; } = DefaultBufferCapacity;
}
