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
            var start = time.GetUtcNow();
            var baseline = await client.GetHistoryAvailabilityAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            store.Commit(gateway, [], new(baseline.CommittedPosition, null, start), []);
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
                await CommitAsync(checkpoint, [], cancellationToken).ConfigureAwait(false);
                return;
            }

            var records = page.Items.SelectMany(item => item.Signals).Select(signal => new LocalRecord(
                signal.ObservationRef,
                Transformation.ToReading(signal, descriptors.GetValueOrDefault((signal.ProviderId, signal.SignalId))))).ToArray();
            var received = page.Items.Max(item => item.Report.ReceivedTimestamp);
            checkpoint = checkpoint with
            {
                Position = page.Items[^1].Position,
                ReceivedThrough = checkpoint.ReceivedThrough > received ? checkpoint.ReceivedThrough : received,
            };
            checkpoint = await CommitAsync(checkpoint, records, cancellationToken).ConfigureAwait(false);
            more = page.HasMore;
        }
        while (more);
    }

    /// <summary>The position cannot be resumed: record the hole and continue from what the gateway has now.</summary>
    private async Task RestartAsync(Checkpoint checkpoint, string reason, CancellationToken cancellationToken)
    {
        var baseline = await client.GetHistoryAvailabilityAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        store.Commit(gateway, [], new(baseline.CommittedPosition, null, now), [new(reason, checkpoint.CheckFrom ?? checkpoint.ReceivedThrough ?? now, null, now)]);
    }

    // Receipt continuity is independent of position. Unknown intervals must be retried even after a restart.
    private async Task<Checkpoint> CommitAsync(Checkpoint checkpoint, LocalRecord[] records, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        // Legacy checkpoints have no evidence for earlier receipts. Never certify that history retroactively.
        if (checkpoint.CheckFrom is not { } from)
        {
            checkpoint = checkpoint with { CheckFrom = now };
            store.Commit(gateway, records, checkpoint, [new("unverifiedHistory", checkpoint.ReceivedThrough ?? now, now, now)]);
            return checkpoint;
        }

        if (from >= now)
        {
            checkpoint = checkpoint with { Pending = checkpoint.Pending || checkpoint.ReceivedThrough >= from };
            store.Commit(gateway, records, checkpoint, []);
            return checkpoint;
        }

        var availability = await client.GetHistoryAvailabilityAsync(Utc(from), Utc(now), cancellationToken).ConfigureAwait(false);
        var coverage = availability.ReceiptCoverage;
        CoverageGapDto[] gaps = coverage.Gaps.Count > 0
            ? [.. coverage.Gaps.Select(gap => new CoverageGapDto(gap.Reason, gap.Interval.From, gap.Interval.To, now))]
            : coverage.Status == Continuity.Partial ? [new("partialCoverage", from, now, now)] : [];
        if (coverage.Status == Continuity.Unknown)
        {
            checkpoint = checkpoint with { Pending = true };
        }
        else
        {
            checkpoint = checkpoint with { CheckFrom = now, Pending = checkpoint.ReceivedThrough >= now };
        }

        store.Commit(gateway, records, checkpoint, gaps);
        return checkpoint;

        static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    }
}
