using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Internal;

internal sealed partial class SignalSubscription
{
    private readonly List<object> pendingLive = [];
    private readonly HashSet<(string Parent, string? Signal)> seen = [];
    private readonly Queue<((string Parent, string? Signal) Identity, DateTimeOffset Receipt)> recent = [];
    private DateTimeOffset? evictedThrough;
    private int buffered;
    private long dropsAtLastRecovery;
    private int IdentityLimit => Math.Max(1024, Recovery.BufferCapacity);
    private bool scanning;
    private string? loss;
    private RecoveryOutcome? outcome;
    public RecoveryOutcome? LastRecovery => Volatile.Read(ref outcome);

    private void BeginRecovery()
    {
        scanning = Recovery.Mode == RecoveryMode.HistoricalBackfill;
        pendingLive.Clear();
        buffered = 0;
        if (scanning && DroppedBatches != dropsAtLastRecovery)
        {
            loss ??= "Live buffer overflow";
        }
    }

    private void NoteLoss()
    {
        if (Recovery.Mode == RecoveryMode.HistoricalBackfill)
        {
            loss ??= "Missing live batches";
        }
    }

    private bool Receive(object batch)
    {
        if (Recovery.Mode != RecoveryMode.HistoricalBackfill)
        {
            return buffer.Writer.TryWrite(batch);
        }
        if (!scanning)
        {
            return PublishUnique(batch);
        }
        var count = batch is SignalBatch s ? s.Observations.Count : ((ReportBatch)batch).Observations.Count;
        if (count > Recovery.BufferCapacity - buffered || pendingLive.Count >= Recovery.BufferCapacity)
        {
            loss = "Recovery buffer overflow";
            Interlocked.Increment(ref dropped);
            return true;
        }
        buffered += count;
        pendingLive.Add(batch);
        return true;
    }

    // Called under sync. Parent references identify reports, but sibling signals share that reference.
    private void Remember(string parent, string? signal, DateTimeOffset receipt)
    {
        seen.Add((parent, signal));
        recent.Enqueue(((parent, signal), receipt));
        if (!scanning)
        {
            TrimIdentities();
        }
    }

    private void TrimIdentities()
    {
        while (recent.Count > IdentityLimit)
        {
            var evicted = recent.Dequeue();
            seen.Remove(evicted.Identity);
            if (evictedThrough == null || evicted.Receipt > evictedThrough)
            {
                evictedThrough = evicted.Receipt;
            }
        }
    }

    // Never evict an overlap identity mid-scan or overwrite an unread recovered occurrence.
    private bool CanPublish(int count)
    {
        return !scanning || (buffer.Reader.Count < BufferCapacity && seen.Count + count <= 2L * IdentityLimit);
    }

    private bool PublishUnique(object batch)
    {
        if (batch is SignalBatch signals)
        {
            var items = signals.Observations.Where(o => !seen.Contains((o.ObservationRef, o.SignalId))).DistinctBy(o => (o.ObservationRef, o.SignalId)).ToArray();
            if (items.Length == 0) { return true; }
            if (!CanPublish(items.Length) || !buffer.Writer.TryWrite(signals with { Observations = items })) { return false; }
            foreach (var item in items) { Remember(item.ObservationRef, item.SignalId, item.ReceivedTimestamp); }
            return true;
        }
        var reports = (ReportBatch)batch;
        var unique = reports.Observations.Where(o => !seen.Contains((o.ObservationRef, null))).DistinctBy(o => o.ObservationRef).ToArray();
        if (unique.Length == 0) { return true; }
        if (!CanPublish(unique.Length) || !buffer.Writer.TryWrite(reports with { Observations = unique })) { return false; }
        foreach (var item in unique) { Remember(item.ObservationRef, null, item.ReceivedTimestamp); }
        return true;
    }

    private bool Eligible(ObservationFlags flags, Validity validity, Availability availability = Availability.Present) =>
        Request.QualityPolicy switch
        {
            QualityPolicy.AllObservations => true,
            QualityPolicy.ExcludeDuplicates => !flags.HasFlag(ObservationFlags.Duplicate),
            _ => (flags & (ObservationFlags.Duplicate | ObservationFlags.OutOfOrder)) == 0 && validity == Validity.Valid && availability == Availability.Present
        };

    private bool PublishOccurrence(HistoryOccurrence occurrence)
    {
        var report = occurrence.Report;
        if (Reports)
        {
            return !selected.Contains(new(report.ProviderId, report.EntityId, report.ReportId)) || !Eligible(report.Flags, report.Validity)
                || PublishUnique(new ReportBatch(Ack.GatewaySessionId, Ack.Generation, SubscriptionId, Ack.Revision, 0, [report]));
        }
        var signals = occurrence.Signals.Where(o => selected.Contains(new(o.ProviderId, o.EntityId, o.SignalId)) &&
            Eligible(o.Flags, o.Validity, o.Availability)).ToArray();
        return PublishUnique(new SignalBatch(Ack.GatewaySessionId, Ack.Generation, SubscriptionId, Ack.Revision, 0, signals));
    }

    internal async Task BackfillAsync(TimeProvider time, TimeSpan timeout, CancellationToken token)
    {
        using var deadline = new CancellationTokenSource(timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromSeconds(30) : timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var ct = linked.Token;
        var end = time.GetUtcNow();
        var start = end - Recovery.Duration!.Value;
        var checkpoint = LastRecovery is { } previous ? previous.Checkpoint : Recovery.Checkpoint;
        var initialDrops = DroppedBatches;
        string? reason = null;
        bool invalid = false;
        bool stopped = false;
        HistoryPosition? baseline = null;

        async Task<HistoryAvailability> CheckAsync(bool final)
        {
            var metadata = await owner.GetHistoryAvailabilityAsync(start.UtcDateTime.ToString("O"), end.UtcDateTime.ToString("O"), ct).ConfigureAwait(false);
            baseline = metadata.CommittedPosition;
            // A pending recorder checkpoint can become provable on the bounded recheck of this same interval.
            var coverage = metadata.ReceiptCoverage;
            if (metadata.Degraded || coverage.Gaps.Count != 0 || coverage.Status == Continuity.Partial ||
                final && coverage.Status != Continuity.Complete)
            {
                reason ??= "Incomplete recording coverage";
            }
            return metadata;
        }

        async Task ScanAsync(HistoryPosition through)
        {
            if (checkpoint == null || checkpoint.Lineage != through.Lineage)
            {
                invalid = true;
                reason = HistoryErrors.ForeignCheckpoint;
                return;
            }
            while (checkpoint != through)
            {
                ct.ThrowIfCancellationRequested();
                var page = await owner.QueryRecoveryAsync(new(checkpoint, through, 256), ct).ConfigureAwait(false);
                if (page.Through != through || page.HasMore && page.Items.Count == 0)
                {
                    throw new MoavConnectionException("Invalid recovery page.");
                }
                foreach (var item in page.Items)
                {
                    ct.ThrowIfCancellationRequested();
                    if (item.Position.Lineage != through.Lineage || item.Position == checkpoint ||
                        item.Signals.Any(s => s.ObservationRef != item.Report.ObservationRef))
                    {
                        throw new MoavConnectionException("Invalid recovery occurrence.");
                    }
                    lock (sync)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!scanning || Status != SubscriptionStatus.Recovering)
                        {
                            return;
                        }
                        if (item.Report.ReceivedTimestamp < start)
                        {
                            reason ??= "Recovery window exceeded";
                        }
                        // Live events carry no durable position. Within the evicted receipt range
                        // even a missing identity may already have been delivered, including timestamp ties.
                        else if (item.Report.ReceivedTimestamp <= evictedThrough)
                        {
                            reason ??= "Deduplication window exceeded";
                        }
                        else if (!PublishOccurrence(item))
                        {
                            stopped = true;
                            loss = "Delivery buffer overflow";
                            return;
                        }
                        checkpoint = item.Position;
                    }
                }
                if (!page.HasMore)
                {
                    if (checkpoint != through)
                    {
                        throw new MoavConnectionException("Incomplete recovery page.");
                    }
                    break;
                }
            }
        }

        try
        {
            var first = await CheckAsync(final: false).ConfigureAwait(false);
            await ScanAsync(first.CommittedPosition).ConfigureAwait(false);
            if (!invalid && !stopped)
            {
                if (first.RecordingLagMs > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(first.RecordingLagMs, 1000)), time, ct).ConfigureAwait(false);
                }
                var recheck = await CheckAsync(final: true).ConfigureAwait(false);
                await ScanAsync(recheck.CommittedPosition).ConfigureAwait(false);
                if (recheck.RecordingLagMs > 0)
                {
                    reason ??= "Persistence lag";
                }
            }
        }
        catch (MoavApiException ex) when (ex.Code is HistoryErrors.ForeignCheckpoint or HistoryErrors.ExpiredCheckpoint or HistoryErrors.InvalidCheckpoint)
        {
            invalid = true;
            reason = ex.Code;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is MoavException or OperationCanceledException)
        {
            reason = ex.Message;
        }

        lock (sync)
        {
            token.ThrowIfCancellationRequested();
            if (IsTerminal || Status == SubscriptionStatus.Interrupted)
            {
                return;
            }
            foreach (var batch in pendingLive)
            {
                if (!PublishUnique(batch))
                {
                    Interlocked.Increment(ref dropped);
                }
            }
            pendingLive.Clear();
            scanning = false;
            TrimIdentities();
            dropsAtLastRecovery = DroppedBatches;
            reason ??= loss;
            if (initialDrops != DroppedBatches)
            {
                reason ??= "Delivery buffer overflow";
            }
            loss = null;
            Volatile.Write(ref outcome, new(invalid ? baseline : checkpoint, reason == null, invalid, reason));
            SetStatus(SubscriptionStatus.Live);
        }
        RaiseStatusChanged();
    }
}
