using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Moav.Application.History.Models;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Application.History.Export;

public sealed partial class HistoryExport
{
    private sealed record SchemaFile(string Revision, string SchemaId, int Version, string Path);

    // Bound the ZIP central directory and revision index independently of observation count.
    private const int MaximumDefinitions = 10000;

    public async Task WriteZipAsync(Stream destination, ExportRequest request, HistoryAvailability metadata, CancellationToken token)
    {
        var revisions = new Dictionary<string, HashSet<StreamKey>>(StringComparer.Ordinal);
        var selected = query.Streams.ToHashSet();
        await using var archive = await ZipArchive.CreateAsync(destination, ZipArchiveMode.Create, true, null, token).ConfigureAwait(false);
        async Task<Stream> EntryAsync(string path) =>
            await archive.CreateEntry(path, CompressionLevel.Fastest).OpenAsync(token).ConfigureAwait(false);

        int definitions = 0;
        int pending = 0;
        await using (var signals = await EntryAsync("signals.ndjson").ConfigureAwait(false))
        {
            await foreach (var row in RowsAsync(query, token).ConfigureAwait(false))
            {
                var signal = row.Observation;
                if (!revisions.TryGetValue(signal.CatalogRevision, out var keys))
                {
                    keys = [];
                    revisions.Add(signal.CatalogRevision, keys);
                }
                if (keys.Add(new(signal.ProviderId, signal.EntityId, signal.SignalId)) && ++definitions > MaximumDefinitions)
                {
                    throw new InvalidDataException("Too many stream revisions. Narrow the interval.");
                }
                await LineAsync(signals, signal, token).ConfigureAwait(false);
                if (++pending == PageSize)
                {
                    await signals.FlushAsync(token).ConfigureAwait(false);
                    pending = 0;
                }
            }
        }

        // A second bounded pass avoids retaining an unbounded set of emitted parent IDs.
        // Only the first matching sibling (in original parent order) emits the full report.
        await using (var reports = await EntryAsync("reports.ndjson").ConfigureAwait(false))
        {
            await foreach (var row in RowsAsync(query, token).ConfigureAwait(false))
            {
                var signal = row.Observation;
                var parent = await store.LookupParentAsync(signal.ObservationRef, token).ConfigureAwait(false);
                if (parent.Item is not { } item || item.Position != row.Position)
                {
                    throw new InvalidDataException("Original parent unavailable.");
                }
                if (item.Occurrence.Signals.First(s => Matches(s, selected)).SignalId == signal.SignalId)
                {
                    await LineAsync(reports, item.Occurrence.Report, token).ConfigureAwait(false);
                }
            }
        }

        var schemas = new List<SchemaFile>();
        await using (var output = await EntryAsync("catalog.json").ConfigureAwait(false))
        {
            await output.WriteAsync("["u8.ToArray(), token).ConfigureAwait(false);
            bool first = true;
            foreach (var (revision, keys) in revisions)
            {
                var catalog = await CatalogAsync(revision, token).ConfigureAwait(false);
                var ids = keys.Select(k => (k.ProviderId, k.Id)).ToHashSet();
                var entities = keys.Select(k => (k.ProviderId, k.EntityId)).ToHashSet();
                var providers = keys.Select(k => k.ProviderId).ToHashSet(StringComparer.Ordinal);
                var signals = catalog.Signals.Where(s => ids.Contains((s.ProviderId, s.Id))).ToArray();
                var owners = signals.Select(s => (s.ProviderId, s.ReportId)).ToHashSet();
                var reports = catalog.Reports.Where(r => owners.Contains((r.ProviderId, r.Id))).ToArray();
                foreach (var (schemaId, version) in reports.Select(r => (r.SchemaId, r.SchemaVersion)).Distinct())
                {
                    schemas.Add(new(revision, schemaId, version, FormattableString.Invariant($"schemas/{schemas.Count}.json")));
                }
                if (!first)
                {
                    await output.WriteAsync(","u8.ToArray(), token).ConfigureAwait(false);
                }
                first = false;
                await JsonSerializer.SerializeAsync(output, catalog with
                {
                    Sources = [.. catalog.Sources.Where(s => providers.Contains(s.ProviderId))],
                    Entities = [.. catalog.Entities.Where(e => entities.Contains((e.ProviderId, e.Id)))],
                    Signals = signals,
                    Reports = reports,
                    Schemas = null
                }, MoavJson.Options, token).ConfigureAwait(false);
            }
            await output.WriteAsync("]"u8.ToArray(), token).ConfigureAwait(false);
        }
        foreach (var group in schemas.GroupBy(s => s.Revision))
        {
            var catalog = await CatalogAsync(group.Key, token).ConfigureAwait(false);
            foreach (var file in group)
            {
                var schema = catalog.Schemas!.Single(s => s.SchemaId == file.SchemaId && s.Version == file.Version);
                await using var output = await EntryAsync(file.Path).ConfigureAwait(false);
                await JsonSerializer.SerializeAsync(output, schema.Schema, MoavJson.Options, token).ConfigureAwait(false);
            }
        }
        var origins = selected.Select(k => k.ProviderId).ToHashSet(StringComparer.Ordinal);
        metadata = metadata with
        {
            ReceiptCoverage = metadata.ReceiptCoverage with
            {
                Gaps = [.. metadata.ReceiptCoverage.Gaps.Where(g => g.ProviderId is null || origins.Contains(g.ProviderId))]
            }
        };
        await using var manifest = await EntryAsync("manifest.json").ConfigureAwait(false);
        await JsonSerializer.SerializeAsync(manifest, new
        {
            formatVersion = "1.0",
            complete = true,
            selection = request,
            coverageScope = "Recorder-wide continuity and availability. Gap details include only global losses and selected providers.",
            metadata,
            revisions = revisions.Keys,
            schemas,
            parentContext = "One full original report per selected parent, including unselected payload fields."
        }, MoavJson.Options, token).ConfigureAwait(false);
    }

    private static ValueTask LineAsync<T>(Stream output, T item, CancellationToken token) =>
        output.WriteAsync(Encoding.UTF8.GetBytes(Json(item) + "\n"), token);

    private bool Matches(SignalObservation s, HashSet<StreamKey> selected)
    {
        var timestamp = query.TimeBasis switch
        {
            HistoryClock.Received => s.ReceivedTimestamp,
            HistoryClock.Source => s.SourceTimestamp,
            _ => s.EffectiveTimestamp
        };
        return timestamp >= query.From && timestamp < query.To &&
            selected.Contains(new(s.ProviderId, s.EntityId, s.SignalId)) &&
            (s.Flags & query.Required) == query.Required && (s.Flags & query.Excluded) == 0 &&
            (query.QualityPolicy == QualityPolicy.AllObservations || !s.Flags.HasFlag(ObservationFlags.Duplicate)) &&
            (query.QualityPolicy != QualityPolicy.ValidMeasurements ||
                (s.Validity == Validity.Valid && s.Availability == Availability.Present && !s.Flags.HasFlag(ObservationFlags.OutOfOrder)));
    }
}
