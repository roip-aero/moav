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
/// Lag uses receipt time of the oldest outstanding occurrence.</summary>
public sealed record RecordingStatus(long Accepted, long Queued, long Committed, long Lost,
    int Depth, int InFlight, long Overflows, long Waits, long Retries, long Failures,
    long Unresolved, StoragePosition? Position, TimeSpan Lag, bool Uncertain, long IngestionLost = 0);

/// <summary>One consumer owns the writer. Complete after admission stops. No storage call runs under the queue lock.</summary>
public sealed class HistoryRecorder : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Queue<(AcceptedOccurrence Item, long Stamp)> queue = new();
    private readonly HashSet<string> pending = new(StringComparer.Ordinal);
    private readonly Queue<RecordingGap> gaps = new();
    private readonly IHistoryCoverage? coverage;
    private DateTimeOffset? savingEvidence;
    private DateTimeOffset? uncertainFrom;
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

    public bool IsUncertain(ReceiptInterval interval)
    {
        ArgumentNullException.ThrowIfNull(interval);
        lock (gate)
        {
            return uncertainFrom < interval.To;
        }
    }

    private void MarkUncertain(DateTimeOffset receipt)
    {
        if (uncertainFrom is null || receipt < uncertainFrom)
        {
            uncertainFrom = receipt;
        }
        status = status with { Uncertain = true };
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
                return status with { Depth = queue.Count, Lag = lag > TimeSpan.Zero ? lag : TimeSpan.Zero };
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
    /// being written, awaiting loss evidence or uncertain. A clean stop requires that none is outstanding.</summary>
    public async Task CheckpointAsync(string session, RecorderEvent kind, CancellationToken token)
    {
        DateTimeOffset through;
        lock (gate)
        {
            if (coverage is null || aborted || kind == RecorderEvent.Stopped &&
                (admissions.Count != 0 || savingEvidence.HasValue || gaps.Count != 0 || status.Uncertain))
            {
                return;
            }
            // Half-open coverage may advance as far as the first uncommitted receipt.
            through = time.GetUtcNow();
            Bound(writingSince);
            Bound(queue.TryPeek(out var head) ? head.Item.Report.ReceivedTimestamp : null);
            Bound(admissions.Count == 0 ? null : admissions.Keys.First());
            Bound(savingEvidence);
            Bound(gaps.Count == 0 ? null : gaps.Min(g => g.Interval.From));
            Bound(uncertainFrom);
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
            if (closing)
            {
                MarkUncertain(item.Report.ReceivedTimestamp);
                status = status with { Lost = status.Lost + 1 };
                return;
            }
            if (queue.Count == options.Capacity)
            {
                var evicted = queue.Dequeue().Item.Report;
                pending.Remove(evicted.ObservationRef);
                AddGap(evicted.ReceivedTimestamp, "recordingOverflow");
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
                MarkUncertain(received);
                return;
            }
            AddGap(received, "ingestionOverflow");
        }
    }

    // Called under gate. Bound evidence independently so a stalled store cannot grow memory.
    private void AddGap(DateTimeOffset received, string reason, bool uncertain = false)
    {
        if (coverage is null ||
            received == DateTimeOffset.MaxValue || gaps.Count >= Math.Max(64, options.Capacity))
        {
            MarkUncertain(received);
            return;
        }
        var start = received.ToUniversalTime();
        gaps.Enqueue(new(new(start, start.AddTicks(1)), reason, uncertain, 1));
        wake?.TrySetResult();
    }

    private async Task DrainAsync(CancellationToken token)
    {
        while (true)
        {
            RecordingGap[] evidence = [];
            Task? wait = null;
            ImmutableArray<AcceptedOccurrence> batch = default;
            lock (gate)
            {
                if (aborted || (closing && queue.Count == 0 && gaps.Count == 0))
                {
                    return;
                }
                if (gaps.Count > 0)
                {
                    evidence = gaps.ToArray();
                    gaps.Clear();
                    savingEvidence = evidence.Min(g => g.Interval.From);
                }
                var delay = queue.TryPeek(out var head)
                    ? options.FlushInterval - time.GetElapsedTime(head.Stamp)
                    : Timeout.InfiniteTimeSpan;
                if (queue.Count == 0 || (!closing && queue.Count < options.BatchSize && delay >= TimeSpan.FromMilliseconds(1)))
                {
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
                else
                {
                    wake = null;
                    var items = ImmutableArray.CreateBuilder<AcceptedOccurrence>(Math.Min(options.BatchSize, queue.Count));
                    while (items.Count < items.Capacity)
                    {
                        items.Add(queue.Dequeue().Item);
                    }
                    batch = items.MoveToImmutable();
                    writingSince = batch[0].Report.ReceivedTimestamp;
                    status = status with { InFlight = batch.Length };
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
                    // Oldest occurrence reached its flush deadline.
                }
                continue;
            }

            foreach (var gap in evidence)
            {
                token.ThrowIfCancellationRequested();
                if (!await TryStoreAsync(() => coverage!.RecordLossAsync(gap, token), token).ConfigureAwait(false))
                {
                    lock (gate)
                    {
                        MarkUncertain(gap.Interval.From);
                    }
                }
            }
            lock (gate)
            {
                savingEvidence = null;
            }
            if (batch.IsDefault)
            {
                continue;
            }
            StoragePosition? position = null;
            var started = time.GetTimestamp();
            await TryStoreAsync(async () =>
            {
                position = await writer.WriteBatchAsync(batch, token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
            options.BatchWritten?.Invoke(time.GetElapsedTime(started));
            lock (gate)
            {
                foreach (var item in batch)
                {
                    pending.Remove(item.Report.ObservationRef);
                }
                if (aborted)
                {
                    if (position is not null)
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
                if (position is null)
                {
                    status = status with { Lost = status.Lost + batch.Length, InFlight = 0 };
                    foreach (var item in batch)
                    {
                        MarkUncertain(item.Report.ReceivedTimestamp);
                        AddGap(item.Report.ReceivedTimestamp, "writeFailure", uncertain: true);
                    }
                }
                else
                {
                    status = status with { Committed = status.Committed + batch.Length, Position = position, InFlight = 0 };
                }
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
                    MarkUncertain(writing);
                }
                if (savingEvidence is { } saving)
                {
                    MarkUncertain(saving);
                }
                foreach (var gap in gaps)
                {
                    MarkUncertain(gap.Interval.From);
                }
                foreach (var (item, _) in queue)
                {
                    MarkUncertain(item.Report.ReceivedTimestamp);
                    pending.Remove(item.Report.ObservationRef);
                }
                status = status with { Unresolved = queue.Count + status.InFlight, InFlight = 0 };
                gaps.Clear();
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
