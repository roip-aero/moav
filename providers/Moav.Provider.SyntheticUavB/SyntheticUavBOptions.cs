namespace Moav.Provider.SyntheticUavB;

/// <summary>Settings of the synthetic UAV B source, read once at construction.</summary>
public sealed record SyntheticUavBOptions
{
    /// <summary>Default report buffer size.</summary>
    public const int DefaultBufferCapacity = 32;

    /// <summary>Largest accepted report buffer size.</summary>
    public const int MaxBufferCapacity = 10_000;

    /// <summary>Largest accepted production interval (one day).</summary>
    public const int MaxIntervalMs = 86_400_000;

    /// <summary>Seed of the event generator.</summary>
    public int Seed { get; init; }

    /// <summary>Production interval. Null uses the report's catalog <c>expectedIntervalMs</c>.</summary>
    public int? IntervalMs { get; init; }

    /// <summary>Reports buffered before production waits for the reader.</summary>
    public int BufferCapacity { get; init; } = DefaultBufferCapacity;

    /// <summary>Optional catalog file replacing the built-in programmatic catalog.</summary>
    public string? CatalogPath { get; init; }
}
