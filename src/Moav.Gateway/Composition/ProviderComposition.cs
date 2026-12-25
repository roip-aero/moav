using Moav.Provider.Abstractions;
using Moav.Provider.Benchmark;
using Moav.Provider.Demo;
using Moav.Provider.GroundStation;
using Moav.Provider.SyntheticUavA;
using Moav.Provider.SyntheticUavB;

namespace Moav.Gateway.Composition;

/// <summary>The ports of the one composed provider adapter.</summary>
/// <param name="Metadata">Catalog source.</param>
/// <param name="Reports">Report stream.</param>
/// <param name="Lifecycle">Initialize, start, stop and release.</param>
internal sealed record ComposedProvider(IMetadataProvider Metadata, IReportSource Reports, IProviderLifecycle Lifecycle)
{
    internal IProviderHealth? Health { get; init; } = Lifecycle as IProviderHealth;
    internal IProviderDiagnostics? Diagnostics { get; init; } = Lifecycle as IProviderDiagnostics;
    internal ISyntheticSessions? Sessions { get; init; } = Lifecycle as ISyntheticSessions;

    /// <summary>Optional operation port; null for a read-only provider.</summary>
    internal IOperationExecutor? Operations { get; init; }
}

/// <summary>Creates the configured provider adapter. Replaceable in tests; production uses <see cref="ProviderComposition"/>.</summary>
internal interface IProviderFactory
{
    /// <summary>Creates the configured provider, or null when <see cref="ProviderType.None"/> is configured.</summary>
    ComposedProvider? Create(ProviderOptions options, TimeProvider time);
}

/// <summary>
/// The single composition switch on <see cref="ProviderOptions.Type"/>. Provider-specific types appear only here; the rest of
/// the gateway works with the provider ports and discovers sources, entities and signals from the catalog.
/// </summary>
internal sealed class ProviderComposition : IProviderFactory
{
    /// <inheritdoc />
    ComposedProvider? IProviderFactory.Create(ProviderOptions options, TimeProvider time) => Create(options, time);

    /// <summary>Creates the configured provider, or null when <see cref="ProviderType.None"/> is configured.</summary>
    public static ComposedProvider? Create(ProviderOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        switch (options.Type)
        {
            case ProviderType.None:
                return null;
            case ProviderType.Demo:
                return Combined(options, time);
            case ProviderType.SyntheticUavA:
                var a = UavA(options, time, options.Dataset ?? SyntheticUavADataset.Fixture);
                return new(a, a, a) { Operations = a };
            case ProviderType.SyntheticUavB:
                var b = UavB(options, time, options.Seed);
                return new(b, b, b) { Operations = b };
            case ProviderType.GroundStation:
                var station = Station(options, time);
                return new(station, station, station) { Operations = station };
            case ProviderType.Benchmark:
                var benchmark = Benchmark(options, time);
                return new(benchmark, benchmark, benchmark);
            default:
                throw new InvalidOperationException($"{ProviderOptions.SectionName}:{nameof(ProviderOptions.Type)} '{options.Type}' is not supported.");
        }
    }

    // Each origin keeps its own seed, clock-driven schedule, session, buffer and health.
    private static ComposedProvider Combined(ProviderOptions options, TimeProvider time)
    {
        var a = UavA(options, time, SyntheticUavADataset.Simulation);
        var b = UavB(options, time, options.Seed is { } seed ? unchecked(seed + 1) : null);
        var station = Station(options, time);
        var demo = new DemoProvider(
            [
                new(DemoRole.UavA, a, a, a, a),
                new(DemoRole.UavB, b, b, b, b),
                new(DemoRole.Station, station, station, station, station),
            ],
            clock: time);
        return new(demo, demo, demo) { Operations = demo };
    }

    private static SyntheticUavAProvider UavA(ProviderOptions options, TimeProvider time, SyntheticUavADataset dataset) =>
        WithCatalog(options.CatalogPath, () => new SyntheticUavAProvider(
            new SyntheticUavAOptions
            {
                Dataset = dataset,
                Seed = options.Seed ?? SyntheticUavAOptions.DefaultSeed,
                IntervalMs = options.IntervalMs,
                CatalogPath = options.CatalogPath,
                BufferCapacity = options.BufferCapacity ?? SyntheticUavAOptions.DefaultBufferCapacity,
            },
            time));

    private static SyntheticUavBProvider UavB(ProviderOptions options, TimeProvider time, int? seed) =>
        WithCatalog(options.CatalogPath, () => new SyntheticUavBProvider(
            new SyntheticUavBOptions
            {
                Seed = seed ?? 0,
                IntervalMs = options.IntervalMs,
                CatalogPath = options.CatalogPath,
                BufferCapacity = options.BufferCapacity ?? SyntheticUavBOptions.DefaultBufferCapacity,
            },
            time));

    private static GroundStationProvider Station(ProviderOptions options, TimeProvider time) =>
        new(
            new GroundStationOptions
            {
                IntervalMs = options.IntervalMs,
                BufferCapacity = options.BufferCapacity ?? GroundStationOptions.DefaultBufferCapacity,
            },
            time);

    internal static BenchmarkOptions BenchmarkSettings(ProviderOptions options) => new()
    {
        Profile = options.Profile ?? BenchmarkProfile.Sustained,
        BufferCapacity = options.BufferCapacity ?? BenchmarkOptions.DefaultBufferCapacity,
    };

    private static BenchmarkProvider Benchmark(ProviderOptions options, TimeProvider time) =>
        new(BenchmarkSettings(options), time);

    private static T WithCatalog<T>(string? catalogPath, Func<T> create)
    {
        try
        {
            return create();
        }
        catch (Exception ex) when (catalogPath is not null &&
            ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidOperationException($"Provider:CatalogPath could not load the synthetic catalog: {ex.Message}", ex);
        }
    }
}
