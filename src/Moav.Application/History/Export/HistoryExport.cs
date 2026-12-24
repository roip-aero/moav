using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;

namespace Moav.Application.History.Export;

public sealed partial class HistoryExport(IHistoryStore store, RawQuery<StreamKey> query, long generation)
{
    // One raw page per pass. No prefetch or open reader across writes.
    public const int PageSize = 256;

    private RawPage<StreamKey, SignalObservation>? firstPage;
    private long expected;

    // Establish the selection before starting the response. No database resources
    // remain open while even the header is blocked on a slow destination.
    public async Task PrepareAsync(CancellationToken token)
    {
        var page = await store.QuerySignalsAsync(query with { CountMatches = true }, token).ConfigureAwait(false);
        if (page.Status != PositionStatus.Available || page.Boundary != query.Boundary ||
            generation != await store.GetRetentionGenerationAsync(token).ConfigureAwait(false))
        {
            throw new InvalidDataException("Retention raced export initialization.");
        }
        expected = page.MatchingRows ?? throw new InvalidDataException("Missing export count.");
        firstPage = page;
    }

    private async IAsyncEnumerable<HistoryItem<SignalObservation>> RowsAsync(RawQuery<StreamKey> selection,
        [EnumeratorCancellation] CancellationToken token)
    {
        var fullPass = selection == query;
        long emitted = 0;
        while (true)
        {
            var page = fullPass ? firstPage : null;
            if (page != null)
            {
                firstPage = null;
            }
            else
            {
                page = await store.QuerySignalsAsync(selection, token).ConfigureAwait(false);
            }
            if (page.Status != PositionStatus.Available || page.Boundary != query.Boundary)
            {
                throw new InvalidDataException("Export boundary unavailable.");
            }
            foreach (var series in page.Series)
            {
                foreach (var item in series.Items)
                {
                    token.ThrowIfCancellationRequested();
                    emitted++;
                    yield return item;
                }
            }
            if (!page.Truncated)
            {
                if (fullPass && emitted != expected)
                {
                    throw new InvalidDataException("Selected rows expired during export.");
                }
                yield break;
            }
            selection = selection with { After = page.Next ?? throw new InvalidDataException("Missing continuation.") };
        }
    }

    private async Task<CatalogManifest> CatalogAsync(string revision, CancellationToken token) =>
        await store.GetCatalogAsync(revision, token).ConfigureAwait(false) ?? throw new InvalidDataException("Original catalog unavailable.");

    // A logical type change requires a new signal ID. Probe one matching observation per stream
    // for retired descriptors, including those whose first value is absent.
    public async Task<bool> IsScalarAsync(StreamKey key, CancellationToken token)
    {
        await foreach (var row in RowsAsync(query with { Streams = [key], Limit = 1 }, token).ConfigureAwait(false))
        {
            var catalog = await CatalogAsync(row.Observation.CatalogRevision, token).ConfigureAwait(false);
            return catalog.Signals.Single(s => s.ProviderId == key.ProviderId && s.Id == key.Id).ValueType
                is not (LogicalValueType.Array or LogicalValueType.Object) && !Structured(row.Observation);
        }
        return true;
    }

    private static bool Structured(SignalObservation signal) => signal.Value?.ValueKind is JsonValueKind.Array or JsonValueKind.Object;

    private static string Quote(string? value) => "\"" + value?.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, MoavJson.Options);

    public async Task WriteCsvAsync(Stream destination, CancellationToken token)
    {
        const string header = "providerId,entityId,signalId,reportId,observationRef,catalogRevision,gatewaySessionId,ingestionSequence,sourceTimestamp,receivedTimestamp,effectiveTimestamp,timestamp,usedReceiptFallback,availability,validity,flags,value\r\n";
        await destination.WriteAsync(Encoding.UTF8.GetBytes(header), token).ConfigureAwait(false);
        await destination.FlushAsync(token).ConfigureAwait(false);
        await foreach (var row in RowsAsync(query, token).ConfigureAwait(false))
        {
            var s = row.Observation;
            if (Structured(s))
            {
                throw new InvalidDataException("Signal type changed within a stream.");
            }
            string?[] fields = [s.ProviderId, s.EntityId, s.SignalId, s.ReportId, s.ObservationRef, s.CatalogRevision,
                s.GatewaySessionId, s.IngestionSequence.ToString(CultureInfo.InvariantCulture),
                s.SourceTimestamp is { } source ? UtcTimestamp.ToWire(source) : null, UtcTimestamp.ToWire(s.ReceivedTimestamp),
                UtcTimestamp.ToWire(s.EffectiveTimestamp), UtcTimestamp.ToWire(row.Timestamp), Json(row.UsedReceiptFallback),
                Json(s.Availability).Trim('"'), Json(s.Validity).Trim('"'), Json(s.Flags),
                s.Value is { ValueKind: JsonValueKind.String } value ? value.GetString() : s.Value?.GetRawText()];
            await destination.WriteAsync(Encoding.UTF8.GetBytes(string.Join(',', fields.Select(Quote)) + "\r\n"), token).ConfigureAwait(false);
        }
    }
}
