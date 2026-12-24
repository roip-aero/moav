using System.Globalization;
using Moav.Client;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Examples.Bff.Downstream;

namespace Moav.Examples.Bff.Records;

/// <summary>
/// Collects one gateway's committed history into the local store. It reads the recovery API rather than a live
/// subscription because only committed occurrences have a durable position to checkpoint. It is independent of every
/// downstream session and registers no upstream interest. One caller at a time.
/// </summary>
public sealed class Collector(string gateway, ICommunicationClient client, RecordStore store, TimeProvider time)
{
    private const int PageSize = 256;

    /// <summary>Stores everything committed since the checkpoint. The first run only takes the starting position.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        if (store.ReadCheckpoint(gateway) is not { } checkpoint)
        {
            var baseline = await client.GetHistoryAvailabilityAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            store.Commit(gateway, [], new(baseline.CommittedPosition, null), []);
            return;
        }

        var catalog = await client.GetCatalogAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var descriptors = catalog.Signals.ToDictionary(signal => (signal.ProviderId, signal.Id));
        bool more;
        do
        {
            RecoveryResult page;
            try
            {
                page = await client.QueryRecoveryAsync(new(checkpoint.Position, Limit: PageSize), cancellationToken).ConfigureAwait(false);
            }
            catch (MoavApiException error) when (error.Code is HistoryErrors.ForeignCheckpoint or HistoryErrors.ExpiredCheckpoint or HistoryErrors.InvalidCheckpoint)
            {
                await RestartAsync(checkpoint, error.Code, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (page.Items.Count == 0)
            {
                break;
            }

            var records = page.Items.SelectMany(item => item.Signals).Select(signal => new LocalRecord(
                signal.ObservationRef,
                Transformation.ToReading(signal, descriptors.GetValueOrDefault((signal.ProviderId, signal.SignalId))))).ToArray();
            var received = page.Items.Max(item => item.Report.ReceivedTimestamp);
            checkpoint = new(page.Items[^1].Position, checkpoint.ReceivedThrough > received ? checkpoint.ReceivedThrough : received);
            store.Commit(gateway, records, checkpoint, []);
            more = page.HasMore;
        }
        while (more);

        await CheckCoverageAsync(checkpoint, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The position cannot be resumed: record the hole and continue from what the gateway has now.</summary>
    private async Task RestartAsync(Checkpoint checkpoint, string reason, CancellationToken cancellationToken)
    {
        var baseline = await client.GetHistoryAvailabilityAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        store.Commit(gateway, [], new(baseline.CommittedPosition, null), [new(reason, checkpoint.ReceivedThrough ?? now, null, now)]);
    }

    /// <summary>A recorder can lose occurrences without breaking positions: ask what it covered since the last record.</summary>
    private async Task CheckCoverageAsync(Checkpoint checkpoint, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (checkpoint.ReceivedThrough is not { } from || from >= now)
        {
            return;
        }

        var availability = await client.GetHistoryAvailabilityAsync(Utc(from), Utc(now), cancellationToken).ConfigureAwait(false);
        var coverage = availability.ReceiptCoverage;
        CoverageGapDto[] gaps = coverage.Gaps.Count > 0
            ? [.. coverage.Gaps.Select(gap => new CoverageGapDto(gap.Reason, gap.Interval.From, gap.Interval.To, now))]
            : coverage.Status == Continuity.Partial ? [new("partialCoverage", from, now, now)] : [];
        if (gaps.Length > 0)
        {
            store.Commit(gateway, [], checkpoint, gaps);
        }

        static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    }
}
