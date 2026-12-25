using System.Collections.Immutable;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;

namespace Moav.Application.History.Recording;

public sealed class TransientStorageException(string message, Exception innerException)
    : IOException(message, innerException);

public sealed record RecordingOptions(int Capacity = 2048, int BatchSize = 100)
{
    public int MaxAttempts { get; init; } = 3;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Told how long each batch write took, including retries, whether or not it succeeded. Must not throw.</summary>
    public Action<TimeSpan>? BatchWritten { get; init; }
}

/// <summary>Queued counts successful admissions including later evictions. Lost counts accepted
/// occurrences only. IngestionLost precedes validation. Waits counts worker waits for data or flush.
/// Lag uses receipt time of the oldest outstanding occurrence. Uncertain means some receipts are lost
/// or unproven and storage does not say so yet.</summary>
public sealed record RecordingStatus(long Accepted, long Queued, long Committed, long Lost,
    int Depth, int InFlight, long Overflows, long Waits, long Retries, long Failures,
    long Unresolved, StoragePosition? Position, TimeSpan Lag, bool Uncertain, long IngestionLost = 0);

/// <summary>One consumer owns the writer. Complete after admission stops. No storage call runs under the queue lock.</summary>
public sealed class HistoryRecorder : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Queue<(AcceptedOccurrence Item, long Stamp)> queue = new();
    private readonly HashSet<string> pending = new(StringComparer.Ordinal);
    // Loss evidence that is not yet durable. Every batch takes all of it, so no committed report lies
    // between two write or queue losses that are still here.
    private readonly List<RecordingGap> gaps = [];
    private RecordingGap[] saving = [];
    private readonly IHistoryCoverage? coverage;
    // Receipts whose loss could not be queued as evidence. Stored as one uncertain gap when possible.
    private ReceiptInterval? unproven;
    // Receipts whose evidence this recorder can no longer store.
    private ReceiptInterval? abandoned;
    private bool unbounded;
    private DateTimeOffset offeredThrough = DateTimeOffset.MinValue;
    private long? evidenceFailedAt;
    private Task cancellation = Task.CompletedTask;
    private bool finished;
    // Receipt times of admissions the processor has not resolved yet.
    private readonly SortedDictionary<DateTimeOffset, int> admissions = [];
    private DateTimeOffset checkpointed = DateTimeOffset.MinValue;
    private readonly IHistoryWriter writer;
    private readonly TimeProvider time;
    private readonly RecordingOptions options;
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private TaskCompletionSource? wake;
    private bool closing;
    private bool aborted;
    private DateTimeOffset? writingSince;
    private RecordingStatus status = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, TimeSpan.Zero, false);

    public HistoryRecorder(IHistoryWriter writer, TimeProvider time, RecordingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.BatchSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxAttempts);
        ValidateDelay(options.RetryDelay);
        ValidateDelay(options.MaxRetryDelay);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxRetryDelay, options.RetryDelay);
        ValidateDelay(options.FlushInterval);
        ValidateDelay(options.ShutdownTimeout);
        this.writer = writer ?? throw new ArgumentNullException(nameof(writer));
        coverage = writer as IHistoryCoverage;
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.options = options;
        var token = stop.Token;
        worker = Task.Run(() => RunAsync(token));
    }

    public Task Completion => worker;

    /// <summary>Whether the interval holds receipts that are lost or unproven and not yet disclosed in storage.
    /// Once an uncertain gap is stored, the store's own coverage answers for its interval.</summary>
    public bool IsUncertain(ReceiptInterval interval)
    {
        ArgumentNullException.ThrowIfNull(interval);
        lock (gate)
        {
            return Overlaps(abandoned) || Overlaps(unproven) ||
                gaps.Concat(saving).Any(g => g.Uncertain && Overlaps(g.Interval));
        }

        bool Overlaps(ReceiptInterval? other) => other is not null && other.From < interval.To && other.To > interval.From;
    }

    // Called under gate.
    private bool Unsettled => unbounded || abandoned is not null || unproven is not null ||
        gaps.Any(g => g.Uncertain) || saving.Any(g => g.Uncertain);

    // A receipt at the end of time has no half-open interval.
    private static ReceiptInterval? Instant(DateTimeOffset receipt) => receipt == DateTimeOffset.MaxValue
        ? null
        : new(receipt.ToUniversalTime(), receipt.ToUniversalTime().AddTicks(1));

    private static ReceiptInterval Hull(ReceiptInterval? first, ReceiptInterval second) => first is null
        ? second
        : new(first.From < second.From ? first.From : second.From, first.To > second.To ? first.To : second.To);

    // Called under gate.
    private void Abandon(ReceiptInterval? interval)
    {
        if (interval is null)
        {
            unbounded = true;
            return;
        }
        abandoned = Hull(abandoned, interval);
    }

    // The deadline bounds the host wait. This task still owns the token and any
    // cancellation callbacks until the last storage operation has returned.
    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            await DrainAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            lock (gate)
            {
                status = status with { Failures = status.Failures + 1 };
            }
        }
        finally
        {
            Task callbacks;
            lock (gate)
            {
                finished = true;
                pending.Clear();
                callbacks = cancellation;
            }
            try
            {
                await callbacks.ConfigureAwait(false);
            }
            catch (AggregateException)
            {
                lock (gate)
                {
                    status = status with { Failures = status.Failures + 1 };
                }
            }
            stop.Dispose();
        }
    }

    private static void ValidateDelay(TimeSpan delay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(delay, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
    }

    public RecordingStatus Status
    {
        get
        {
            lock (gate)
            {
                var oldest = writingSince ?? (queue.TryPeek(out var head) ? head.Item.Report.ReceivedTimestamp : (DateTimeOffset?)null);
                var lag = oldest.HasValue ? time.GetUtcNow() - oldest.Value : TimeSpan.Zero;
                return status with { Depth = queue.Count, Lag = lag > TimeSpan.Zero ? lag : TimeSpan.Zero, Uncertain = Unsettled };
            }
        }
    }

    // The pump registers before waiting for channel space. The single processor
    // resolves the admission only after rejection or handoff to Offer.
    internal DateTimeOffset Admit()
    {
        lock (gate)
        {
            var received = time.GetUtcNow();
            admissions[received] = admissions.GetValueOrDefault(received) + 1;
            return received;
        }
    }

    public void AdmissionProcessed(DateTimeOffset received)
    {
        lock (gate)
        {
            Release(received);
        }
    }

    // Called under gate.
    private void Release(DateTimeOffset received)
    {
        if (admissions.TryGetValue(received, out var count))
        {
            if (count == 1)
            {
                admissions.Remove(received);
            }
            else
            {
                admissions[received] = count - 1;
            }
        }
    }

    /// <summary>Advance coverage as far as the oldest receipt that is not yet durable: admitted, queued,
    /// being written or awaiting loss evidence. A clean stop requires that none is outstanding.</summary>
    public async Task CheckpointAsync(string session, RecorderEvent kind, CancellationToken token)
    {
        DateTimeOffset through;
        lock (gate)
        {
            if (coverage is null || aborted || kind == RecorderEvent.Stopped &&
                (admissions.Count != 0 || saving.Length != 0 || gaps.Count != 0 || Unsettled))
            {
                return;
            }
            // Half-open coverage may advance as far as the first uncommitted receipt.
            through = time.GetUtcNow();
            Bound(writingSince);
            Bound(queue.TryPeek(out var head) ? head.Item.Report.ReceivedTimestamp : null);
            Bound(admissions.Count == 0 ? null : admissions.Keys.First());
            foreach (var gap in saving.Concat(gaps))
            {
                Bound(gap.Interval.From);
            }
            Bound(unproven?.From);
            Bound(abandoned?.From);
            if (kind == RecorderEvent.Checkpoint && through <= checkpointed)
            {
                return;
            }
        }
        await coverage.RecordLifecycleAsync(new(session, kind, through), token).ConfigureAwait(false);
        lock (gate)
        {
            if (through > checkpointed)
            {
                checkpointed = through;
            }
        }

        void Bound(DateTimeOffset? receipt)
        {
            if (receipt < through)
            {
                through = receipt.Value;
            }
        }
    }

    public bool IsPending(string reference)
    {
        lock (gate)
        {
            return pending.Contains(reference);
        }
    }

    public void Offer(AcceptedOccurrence item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (gate)
        {
            status = status with { Accepted = status.Accepted + 1 };
            if (item.Report.ReceivedTimestamp > offeredThrough)
            {
                offeredThrough = item.Report.ReceivedTimestamp;
            }
            if (closing)
            {
                Abandon(Instant(item.Report.ReceivedTimestamp));
                status = status with { Lost = status.Lost + 1 };
                return;
            }
            if (queue.Count == options.Capacity)
            {
                var evicted = queue.Dequeue().Item.Report;
                pending.Remove(evicted.ObservationRef);
                // Evictions leave the head in order; nothing between them is committed.
                AddLoss(evicted.ReceivedTimestamp, "recordingOverflow", mergeable: true);
                status = status with { Lost = status.Lost + 1, Overflows = status.Overflows + 1 };
            }
            pending.Add(item.Report.ObservationRef);
            queue.Enqueue((item, time.GetTimestamp()));
            status = status with { Queued = status.Queued + 1 };
            if (queue.Count == 1 || queue.Count >= options.BatchSize)
            {
                wake?.TrySetResult();
            }
        }
    }

    internal void RecordIngestionLoss(DateTimeOffset received)
    {
        lock (gate)
        {
            status = status with { IngestionLost = status.IngestionLost + 1 };
            // An evicted report never reaches the processor.
            Release(received);
            if (closing)
            {
                Abandon(Instant(received));
                return;
            }
            AddLoss(received, "ingestionOverflow", NothingSurvivedSinceLastIngestionLoss(received));
        }
    }

    // Called under gate. A merged interval must not reach across a report that may still be committed.
    private bool NothingSurvivedSinceLastIngestionLoss(DateTimeOffset received)
    {
        var index = gaps.FindLastIndex(g => g.Reason == "ingestionOverflow");
        if (index < 0)
        {
            return false;
        }
        var through = gaps[index].Interval.To;
        if (offeredThrough >= through)
        {
            return false;
        }
        foreach (var admitted in admissions.Keys)
        {
            if (admitted >= received)
            {
                break;
            }
            if (admitted >= through)
            {
                return false;
            }
        }
        return true;
    }

    // Called under gate.
    private void AddLoss(DateTimeOffset received, string reason, bool mergeable)
    {
        if (Instant(received) is not { } interval)
        {
            unbounded = true;
            return;
        }
        AddGap(new(interval, reason, false, 1), mergeable);
    }

    // Called under gate. Bound evidence independently so a stalled store cannot grow memory.
    private void AddGap(RecordingGap gap, bool mergeable)
    {
        if (coverage is null)
        {
            Abandon(gap.Interval);
            return;
        }
        var index = mergeable ? gaps.FindLastIndex(g => g.Reason == gap.Reason) : -1;
        if (index >= 0)
        {
            var last = gaps[index];
            gaps[index] = last with { Interval = Hull(last.Interval, gap.Interval), LostCount = last.LostCount + gap.LostCount };
        }
        else if (gaps.Count < Math.Max(64, options.Capacity))
        {
            gaps.Add(gap);
        }
        else
        {
            unproven = Hull(unproven, gap.Interval);
        }
        // Queued reports carry the evidence with them; only an idle worker needs waking for it.
        if (queue.Count == 0)
        {
            wake?.TrySetResult();
        }
    }

    // Called under gate.
    private RecordingGap[] TakeEvidence()
    {
        if (unproven is not null)
        {
            gaps.Add(new(unproven, "unproven", true));
            unproven = null;
        }
        saving = [.. gaps];
        gaps.Clear();
        return saving;
    }

    // Called under gate. Keep failed evidence for the next write. Nothing was committed since it
    // was taken, so write and queue losses may be joined; ingestion losses may straddle survivors.
    private void Requeue(IEnumerable<RecordingGap> failed)
    {
        var newer = gaps.ToArray();
        gaps.Clear();
        foreach (var gap in failed.Concat(newer))
        {
            AddGap(gap, mergeable: gap.Reason is "writeFailure" or "recordingOverflow" or "unproven");
        }
    }

    private async Task DrainAsync(CancellationToken token)
    {
        while (true)
        {
            RecordingGap[] evidence = [];
            Task? wait = null;
            ImmutableArray<AcceptedOccurrence> batch = [];
            lock (gate)
            {
                var owed = gaps.Count > 0 || unproven is not null;
                if (aborted || (closing && queue.Count == 0 && !owed))
                {
                    return;
                }
                var delay = queue.TryPeek(out var head)
                    ? options.FlushInterval - time.GetElapsedTime(head.Stamp)
                    : Timeout.InfiniteTimeSpan;
                if (queue.Count != 0 && (closing || queue.Count >= options.BatchSize || delay < TimeSpan.FromMilliseconds(1)))
                {
                    wake = null;
                    var items = ImmutableArray.CreateBuilder<AcceptedOccurrence>(Math.Min(options.BatchSize, queue.Count));
                    while (items.Count < items.Capacity)
                    {
                        items.Add(queue.Dequeue().Item);
                    }
                    batch = items.MoveToImmutable();
                    evidence = TakeEvidence();
                    writingSince = batch[0].Report.ReceivedTimestamp;
                    status = status with { InFlight = batch.Length };
                }
                else
                {
                    // With nothing queued, write the evidence alone, pacing retries against a failing store.
                    if (queue.Count == 0 && owed)
                    {
                        var backoff = evidenceFailedAt is { } failed && !closing
                            ? options.MaxRetryDelay - time.GetElapsedTime(failed)
                            : TimeSpan.Zero;
                        if (backoff < TimeSpan.FromMilliseconds(1))
                        {
                            evidence = TakeEvidence();
                        }
                        else
                        {
                            delay = backoff;
                        }
                    }
                    if (evidence.Length == 0)
                    {
                        status = status with { Waits = status.Waits + 1 };
                        wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        wait = wake.Task.WaitAsync(delay, time, token);
                        // A controlled clock may advance between computing the delay and arming the timer.
                        if (queue.Count != 0 && time.GetElapsedTime(head.Stamp) >= options.FlushInterval)
                        {
                            wake.TrySetResult();
                        }
                    }
                }
            }
            if (wait != null)
            {
                try
                {
                    await wait.ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Oldest occurrence reached its flush deadline, or evidence is due again.
                }
                continue;
            }

            await StoreAsync(batch, evidence, token).ConfigureAwait(false);
        }
    }

    private async Task StoreAsync(ImmutableArray<AcceptedOccurrence> batch, RecordingGap[] evidence, CancellationToken token)
    {
        StoragePosition? position = null;
        // An evidence writer commits the gaps with the batch, in one transaction.
        var combined = writer as IHistoryEvidenceWriter;
        var stored = 0;
        if (combined is null)
        {
            while (stored < evidence.Length)
            {
                token.ThrowIfCancellationRequested();
                var gap = evidence[stored];
                if (!await TryStoreAsync(() => coverage!.RecordLossAsync(gap, token), token).ConfigureAwait(false))
                {
                    break;
                }
                stored++;
            }
        }
        var written = false;
        if (!batch.IsEmpty || (combined is not null && evidence.Length != 0))
        {
            var started = time.GetTimestamp();
            written = await TryStoreAsync(async () =>
            {
                position = combined is null
                    ? await writer.WriteBatchAsync(batch, token).ConfigureAwait(false)
                    : await combined.WriteBatchAsync(batch, [.. evidence], token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
            if (!batch.IsEmpty)
            {
                options.BatchWritten?.Invoke(time.GetElapsedTime(started));
            }
        }
        lock (gate)
        {
            foreach (var item in batch)
            {
                pending.Remove(item.Report.ObservationRef);
            }
            if (aborted)
            {
                if (!batch.IsEmpty && written)
                {
                    status = status with
                    {
                        Committed = status.Committed + batch.Length,
                        Position = position,
                        Unresolved = status.Unresolved - batch.Length
                    };
                }
                return;
            }
            writingSince = null;
            saving = [];
            RecordingGap[] failed = combined is null ? evidence[stored..] : written ? [] : evidence;
            evidenceFailedAt = batch.IsEmpty && failed.Length != 0 ? time.GetTimestamp() : null;
            if (closing && batch.IsEmpty)
            {
                // No later write will come for it.
                foreach (var gap in failed)
                {
                    Abandon(gap.Interval);
                }
                failed = [];
            }
            RecordingGap[] lost = [];
            if (!batch.IsEmpty && !written)
            {
                status = status with { Lost = status.Lost + batch.Length };
                var from = batch.Min(i => i.Report.ReceivedTimestamp).ToUniversalTime();
                var through = batch.Max(i => i.Report.ReceivedTimestamp).ToUniversalTime();
                if (through == DateTimeOffset.MaxValue)
                {
                    unbounded = true;
                }
                else
                {
                    lost = [new(new(from, through.AddTicks(1)), "writeFailure", true, batch.Length)];
                }
            }
            else if (!batch.IsEmpty)
            {
                status = status with { Committed = status.Committed + batch.Length, Position = position };
            }
            status = status with { InFlight = 0 };
            // Older evidence first, then this batch, then whatever was lost while it was being written.
            if (failed.Length != 0 || lost.Length != 0)
            {
                Requeue(failed.Concat(lost));
            }
        }
    }

    // Retry only atomic operations. Keep the same observation references on every attempt.
    private async Task<bool> TryStoreAsync(Func<Task> operation, CancellationToken token)
    {
        var delay = options.RetryDelay;
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await operation().ConfigureAwait(false);
                return true;
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                Task backoff;
                lock (gate)
                {
                    if (aborted)
                    {
                        return false;
                    }
                    status = status with { Failures = status.Failures + 1 };
                    if (attempt >= options.MaxAttempts ||
                        error is not (IOException or TimeoutException or System.Data.Common.DbException { IsTransient: true }))
                    {
                        return false;
                    }
                    backoff = Task.Delay(delay, time, token);
                    status = status with { Retries = status.Retries + 1 };
                }
                await backoff.ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(options.MaxRetryDelay.Ticks, delay.Ticks * 2));
            }
        }
    }

    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (aborted)
            {
                return;
            }
            closing = true;
            wake?.TrySetResult();
        }
        try
        {
            await worker.WaitAsync(options.ShutdownTimeout, time, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            lock (gate)
            {
                if (aborted || finished)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return;
                }
                aborted = true;
                if (writingSince is { } writing)
                {
                    Abandon(Instant(writing));
                }
                foreach (var gap in saving.Concat(gaps))
                {
                    Abandon(gap.Interval);
                }
                if (unproven is not null)
                {
                    Abandon(unproven);
                    unproven = null;
                }
                foreach (var (item, _) in queue)
                {
                    Abandon(Instant(item.Report.ReceivedTimestamp));
                    pending.Remove(item.Report.ObservationRef);
                }
                status = status with { Unresolved = queue.Count + status.InFlight, InFlight = 0 };
                gaps.Clear();
                saving = [];
                queue.Clear();
                writingSince = null;
                cancellation = stop.CancelAsync();
            }
            if (error is OperationCanceledException)
            {
                throw;
            }
        }
    }

    public ValueTask DisposeAsync() => new(CompleteAsync(CancellationToken.None));
}
