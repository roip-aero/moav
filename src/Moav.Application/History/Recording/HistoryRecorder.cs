using System.Collections.Immutable;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;

namespace Moav.Application.History.Recording;

public sealed record RecordingOptions(int Capacity = 1024, int BatchSize = 100)
{
    public int MaxAttempts { get; init; } = 3;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);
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
    private readonly Queue<RecordingGap> gaps = new();
    private readonly IHistoryCoverage? coverage;
    private bool savingEvidence;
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
        worker = Task.Run(() => DrainAsync(token));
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

    public void Offer(AcceptedOccurrence item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (gate)
        {
            status = status with { Accepted = status.Accepted + 1 };
            if (closing)
            {
                status = status with { Lost = status.Lost + 1, Uncertain = true };
                return;
            }
            if (queue.Count == options.Capacity)
            {
                AddGap(queue.Dequeue().Item.Report.ReceivedTimestamp, "recordingOverflow");
                status = status with { Lost = status.Lost + 1, Overflows = status.Overflows + 1 };
            }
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
            if (closing)
            {
                status = status with { Uncertain = true };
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
            status = status with { Uncertain = true };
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
                    savingEvidence = true;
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
                        status = status with { Uncertain = true };
                    }
                }
            }
            lock (gate)
            {
                savingEvidence = false;
            }
            if (batch.IsDefault)
            {
                continue;
            }
            StoragePosition? position = null;
            await TryStoreAsync(async () =>
            {
                position = await writer.WriteBatchAsync(batch, token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
            lock (gate)
            {
                if (aborted)
                {
                    return;
                }
                writingSince = null;
                if (position is null)
                {
                    status = status with { Lost = status.Lost + batch.Length, InFlight = 0, Uncertain = true };
                    foreach (var item in batch)
                    {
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
                if (aborted)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return;
                }
                aborted = true;
                var pending = queue.Count + status.InFlight;
                status = status with { Unresolved = pending, Uncertain = status.Uncertain || pending > 0 || savingEvidence || gaps.Count != 0, InFlight = 0 };
                gaps.Clear();
                queue.Clear();
                writingSince = null;
                _ = stop.CancelAsync();
            }
            if (error is OperationCanceledException)
            {
                throw;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        stop.Dispose();
    }
}
