using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Infrastructure.Sqlite;
using Moav.Provider.Benchmark;

namespace Moav.Load;

/// <summary>The benchmark catalog as the gateway compiles it, and history for the one-hour series query.</summary>
internal static class Seed
{
    /// <summary>Signals ordered so that the 25 fields of the first fast reports come first.</summary>
    public static async Task<CatalogManifest> CatalogAsync(CancellationToken token)
    {
        await using var provider = new BenchmarkProvider();
        var catalog = await provider.LoadCatalogAsync(token);
        return CatalogCompiler.Compile(catalog, "benchmark").Manifest;
    }

    /// <summary>
    /// Writes <paramref name="span"/> of past reports of the first fast report definition (5 per second, 25 signals), which
    /// owns every series the aggregate query reads, with recorder coverage over the same interval.
    /// </summary>
    public static async Task<int> HistoryAsync(string path, CatalogManifest catalog, TimeSpan span, int seed, CancellationToken token)
    {
        using var store = new SqliteHistoryStore(path);
        await store.SaveCatalogAsync(catalog, token);
        var end = DateTimeOffset.UtcNow;
        var start = end - span;
        var count = (int)(span.TotalSeconds * 5);
        var random = new Random(seed);
        await store.RecordLifecycleAsync(new("gw-seed", RecorderEvent.Started, start), token);
        var batch = ImmutableArray.CreateBuilder<AcceptedOccurrence>();
        for (var i = 0; i < count; i++)
        {
            batch.Add(Occurrence(catalog, "gw-seed", i + 1, start.AddMilliseconds(i * 200), random));
            if (batch.Count == 500 || i == count - 1)
            {
                await store.WriteBatchAsync(batch.ToImmutable(), token);
                batch.Clear();
            }
        }

        await store.RecordLifecycleAsync(new("gw-seed", RecorderEvent.Stopped, end), token);
        return count;
    }

    /// <summary>One report of the first fast definition, with a value for each of its signals.</summary>
    public static AcceptedOccurrence Occurrence(CatalogManifest catalog, string gateway, long sequence, DateTimeOffset at, Random random)
    {
        var report = catalog.Reports[0];
        var signals = catalog.Signals.Where(s => s.ReportId == report.Id).ToArray();
        var entity = catalog.Entities[0].Id;
        var values = signals.ToDictionary(s => s.ValuePath[1..], _ => random.Next(1000), StringComparer.Ordinal);
        var data = JsonSerializer.SerializeToElement(values);
        var reference = string.Create(CultureInfo.InvariantCulture, $"{gateway}-{sequence}");
        var observation = new ReportObservation(report.ProviderId, entity, report.Id, catalog.Revision, report.SchemaVersion, "seed",
            reference, gateway, sequence, reference, at, at, data, Validity.Valid, ObservationFlags.None);
        return new(observation, [.. signals.Select(s => new SignalObservation(report.ProviderId, entity, s.Id, report.Id, reference,
            catalog.Revision, gateway, sequence, at, at, at, data.GetProperty(s.ValuePath[1..]), Availability.Present,
            Validity.Valid, ObservationFlags.None))]);
    }
}
