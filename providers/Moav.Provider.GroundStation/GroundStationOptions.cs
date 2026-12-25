namespace Moav.Provider.GroundStation;

/// <summary>Settings of the synthetic ground station, read once at construction.</summary>
public sealed record GroundStationOptions
{
    /// <summary>Default report buffer size.</summary>
    public const int DefaultBufferCapacity = 32;

    /// <summary>Largest accepted report buffer size.</summary>
    public const int MaxBufferCapacity = 10_000;

    /// <summary>Largest accepted production interval (one day).</summary>
    public const int MaxIntervalMs = 86_400_000;

    /// <summary>Production interval. Null uses the report's catalog <c>expectedIntervalMs</c>.</summary>
    public int? IntervalMs { get; init; }

    /// <summary>Reports buffered before production waits for the reader.</summary>
    public int BufferCapacity { get; init; } = DefaultBufferCapacity;
}
