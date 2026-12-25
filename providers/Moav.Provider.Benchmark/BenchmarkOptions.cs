namespace Moav.Provider.Benchmark;

/// <summary>Rate profile of the benchmark source.</summary>
public enum BenchmarkProfile
{
    /// <summary>The definition's rates throughout.</summary>
    Sustained,

    /// <summary>The definition's peak rates for its peak duration after each start, then sustained.</summary>
    Peak,
}

/// <summary>Settings of the benchmark source, read once at construction.</summary>
public sealed record BenchmarkOptions
{
    /// <summary>Default report buffer size.</summary>
    public const int DefaultBufferCapacity = 1024;

    /// <summary>Largest accepted report buffer size.</summary>
    public const int MaxBufferCapacity = 100_000;

    /// <summary>Rate profile.</summary>
    public BenchmarkProfile Profile { get; init; }

    /// <summary>Reports buffered before production waits for the reader and counts reports as delayed.</summary>
    public int BufferCapacity { get; init; } = DefaultBufferCapacity;

    /// <summary>Optional definition file replacing the built-in <c>synthetic/benchmark/definition.json</c>.</summary>
    public string? DefinitionPath { get; init; }
}
