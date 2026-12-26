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

    /// <summary>
    /// Writes the supported workload's past: every report definition at its catalog rate, through the store's own append
    /// path, from <paramref name="span"/> ago until the writing has caught up with the clock. Retention runs as it goes, so
    /// the database has reused freed pages like one that has recorded for longer than it retains.
    /// </summary>
    public static async Task<long> WorkloadAsync(string path, CatalogManifest catalog, TimeSpan span, TimeSpan retention, int seed,
        CancellationToken token)
    {
        using var store = new SqliteHistoryStore(path);
        await store.SaveCatalogAsync(catalog, token);
        var entity = catalog.Entities[0].Id;
        var bySignal = catalog.Signals.GroupBy(s => s.ReportId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        // One second of the schedule in due order: a definition's reports are spread evenly over it.
        var definitions = catalog.Reports.GroupBy(r => r.ExpectedIntervalMs!.Value).ToArray();
        var slots = definitions.SelectMany(group =>
        {
            var reports = group.ToArray();
            var rate = 1000 / (int)group.Key;
            return Enumerable.Range(0, rate * reports.Length).Select(i =>
                (Offset: TimeSpan.FromTicks((i + 1) * TimeSpan.TicksPerSecond / (rate * reports.Length)),
                    Report: reports[i % reports.Length], Occurrence: i / reports.Length));
        }).OrderBy(s => s.Offset).ToArray();
        var random = new Random(seed);
        var start = DateTimeOffset.UtcNow - span;
        // The seeding session's name: the final accounting leaves its reports out.
        await store.RecordLifecycleAsync(new("gw-seed", RecorderEvent.Started, start), token);
        var batch = ImmutableArray.CreateBuilder<AcceptedOccurrence>();
        var written = 0L;
        var reported = start;
        for (var second = 0L; start.AddSeconds(second) < DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1); second++)
        {
            foreach (var (offset, report, occurrence) in slots)
            {
                var at = start.AddSeconds(second) + offset;
                var signals = bySignal[report.Id];
                // A cycling definition measures one window of its fields per report.
                var present = (int)(signals.Length * report.ExpectedIntervalMs!.Value / signals[0].ExpectedIntervalMs!.Value);
                var index = (second * (1000 / (int)report.ExpectedIntervalMs.Value)) + occurrence;
                var first = (int)(index % (signals.Length / present)) * present;
                var values = Enumerable.Range(first, present)
                    .ToDictionary(i => signals[i].ValuePath[1..], _ => random.Next(1000), StringComparer.Ordinal);
                var data = JsonSerializer.SerializeToElement(values);
                var sequence = ++written;
                var reference = string.Create(CultureInfo.InvariantCulture, $"gw-seed-{sequence}");
                batch.Add(new(new(report.ProviderId, entity, report.Id, catalog.Revision, report.SchemaVersion, "prefill",
                    reference, "gw-seed", sequence, reference, at, at, data, Validity.Valid, ObservationFlags.None),
                    [.. signals.Select(s => data.TryGetProperty(s.ValuePath[1..], out var value)
                        ? new SignalObservation(report.ProviderId, entity, s.Id, report.Id, reference, catalog.Revision,
                            "gw-seed", sequence, at, at, at, value, Availability.Present, Validity.Valid, ObservationFlags.None)
                        : new SignalObservation(report.ProviderId, entity, s.Id, report.Id, reference, catalog.Revision,
                            "gw-seed", sequence, at, at, at, null, Availability.Absent, Validity.Valid, ObservationFlags.None))]));
                if (batch.Count < 500)
                {
                    continue;
                }

                await store.WriteBatchAsync(batch.ToImmutable(), token);
                batch.Clear();
                // About every half minute of history, as the gateway's maintenance does.
                while (written % 10_000 == 0
                    && (await store.ApplyRetentionAsync(new(at - retention, 10_000), token)).Removed == 10_000)
                {
                }
            }

            if (start.AddSeconds(second) - reported >= TimeSpan.FromMinutes(5))
            {
                reported = start.AddSeconds(second);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"prefill: {written} reports written, {(DateTimeOffset.UtcNow - reported).TotalMinutes:0.0} minutes behind the clock"));
            }
        }

        if (batch.Count > 0)
        {
            await store.WriteBatchAsync(batch.ToImmutable(), token);
        }

        await store.RecordLifecycleAsync(new("gw-seed", RecorderEvent.Stopped, DateTimeOffset.UtcNow), token);
        return written;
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
