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
    private DateTimeOffset? newestReceipt;
    private DateTimeOffset? interruptedAt;
    private int buffered;
    private long dropsAtLastRecovery;
    private int IdentityLimit => Math.Max(1024, Recovery.BufferCapacity);
    private bool scanning;
    private string? loss;
    private RecoveryOutcome? outcome;
    public RecoveryOutcome? LastRecovery => Volatile.Read(ref outcome);

    /// <summary>Batches published to the reader and not yet read. For tests.</summary>
    internal int QueuedBatches => buffer.Reader.Count;

    /// <summary>Live batches held until the recovery scan has published its history. For tests.</summary>
    internal int HeldBatches
    {
        get
        {
            lock (sync)
            {
                return pendingLive.Count;
            }
        }
    }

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
            return Write(batch);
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
        if (newestReceipt == null || receipt > newestReceipt)
        {
            newestReceipt = receipt;
        }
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
        return !scanning || ((Sink != null || buffer.Reader.Count < BufferCapacity) && seen.Count + count <= 2L * IdentityLimit);
    }

    /// <summary>An internal consumer (the cache) that takes batches in the receive path instead of the buffer.</summary>
    internal Action<object>? Sink { get; init; }

    private bool Write(object batch)
    {
        if (Sink is null)
        {
            return buffer.Writer.TryWrite(batch);
        }

        Sink(batch);
        return true;
    }

    private bool PublishUnique(object batch)
    {
        if (batch is SignalBatch signals)
        {
            var items = signals.Observations.Where(o => !seen.Contains((o.ObservationRef, o.SignalId))).DistinctBy(o => (o.ObservationRef, o.SignalId)).ToArray();
            if (items.Length == 0) { return true; }
            if (!CanPublish(items.Length) || !Write(signals with { Observations = items })) { return false; }
            foreach (var item in items) { Remember(item.ObservationRef, item.SignalId, item.ReceivedTimestamp); }
            return true;
        }
        var reports = (ReportBatch)batch;
        var unique = reports.Observations.Where(o => !seen.Contains((o.ObservationRef, null))).DistinctBy(o => o.ObservationRef).ToArray();
        if (unique.Length == 0) { return true; }
        if (!CanPublish(unique.Length) || !Write(reports with { Observations = unique })) { return false; }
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

    // Called under sync. True when the subscription selects something in it that it has not published.
    private bool Unpublished(HistoryOccurrence occurrence)
    {
        var report = occurrence.Report;
        return Reports
            ? selected.Contains(new(report.ProviderId, report.EntityId, report.ReportId)) && Eligible(report.Flags, report.Validity) &&
                !seen.Contains((report.ObservationRef, null))
            : occurrence.Signals.Any(o => selected.Contains(new(o.ProviderId, o.EntityId, o.SignalId)) &&
                Eligible(o.Flags, o.Validity, o.Availability) && !seen.Contains((o.ObservationRef, o.SignalId)));
    }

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
        var window = Recovery.Duration!.Value;
        DateTimeOffset interrupted;
        DateTimeOffset start;
        lock (sync)
        {
            interrupted = interruptedAt is { } at && at < end ? at : end.AddMilliseconds(-1);
            // The newest delivered receipt is gateway time, so it still bounds the outage when our clock is ahead.
            start = newestReceipt is { } newest && newest < interrupted ? newest : interrupted;
        }
        var exceeded = end - interrupted > window;
        if (start < end - window)
        {
            start = end - window;
        }
        // A long-lived subscription's checkpoint precedes commits it already delivered live. Skip the old ones.
        var oldest = exceeded ? start : interrupted - window;
        var checkpoint = LastRecovery is { } previous ? previous.Checkpoint : Recovery.Checkpoint;
        var initialDrops = DroppedBatches;
        string? reason = exceeded ? "Recovery window exceeded" : null;
        bool invalid = false;
        bool stopped = false;
        HistoryPosition? baseline = null;

        // Coverage of the pinned range is the only completeness evidence. Unknown without gaps means the recorder
        // has not reached the end of the range yet; the recovery deadline bounds the wait.
        async Task<HistoryAvailability> CheckAsync()
        {
            for (var pause = 50; ; pause = Math.Min(pause * 2, 1000))
            {
                var metadata = await owner.GetHistoryAvailabilityAsync(start.UtcDateTime.ToString("O"), end.UtcDateTime.ToString("O"), ct).ConfigureAwait(false);
                baseline = metadata.CommittedPosition;
                var coverage = metadata.ReceiptCoverage;
                if (coverage.Gaps.Count != 0 || coverage.Status == Continuity.Partial)
                {
                    reason ??= "Incomplete recording coverage";
                    return metadata;
                }
                // A missing or foreign checkpoint fails in the scan; waiting cannot repair it.
                if (coverage.Status == Continuity.Complete || checkpoint?.Lineage != metadata.CommittedPosition.Lineage)
                {
                    return metadata;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(pause), time, ct).ConfigureAwait(false);
            }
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
                        // Delivery follows receipt order: anything older than an evicted identity was delivered.
                        if (item.Report.ReceivedTimestamp >= oldest && !(item.Report.ReceivedTimestamp < evictedThrough) && Unpublished(item))
                        {
                            // Live events carry no durable position, so a timestamp tie is ambiguous.
                            if (item.Report.ReceivedTimestamp == evictedThrough)
                            {
                                reason ??= "Deduplication window exceeded";
                            }
                            else if (!PublishOccurrence(item))
                            {
                                stopped = true;
                                loss = "Delivery buffer overflow";
                                return;
                            }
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
            var first = await CheckAsync().ConfigureAwait(false);
            await ScanAsync(first.CommittedPosition).ConfigureAwait(false);
            if (!invalid && !stopped)
            {
                if (first.RecordingLagMs > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(first.RecordingLagMs, 1000)), time, ct).ConfigureAwait(false);
                }
                var second = await CheckAsync().ConfigureAwait(false);
                await ScanAsync(second.CommittedPosition).ConfigureAwait(false);
            }
        }
        catch (MoavApiException ex) when (ex.Code is HistoryErrors.ForeignCheckpoint or HistoryErrors.ExpiredCheckpoint or HistoryErrors.InvalidCheckpoint)
        {
            invalid = true;
            reason = ex.Code;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is MoavException or OperationCanceledException)
        {
            reason ??= deadline.IsCancellationRequested ? "Recovery timed out" : ex.Message;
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
            interruptedAt = null;
            Volatile.Write(ref outcome, new(invalid ? baseline : checkpoint, reason == null, invalid, reason));
            SetStatus(SubscriptionStatus.Live);
        }
        RaiseStatusChanged();
    }
}
