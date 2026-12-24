using System.Threading.Channels;
using Moav.Application.Ingestion;
using Moav.Contracts.Subscriptions;

namespace Moav.Application.Live;

/// <summary>Items drained from a subscription queue.</summary>
/// <param name="Observations">Observations in admission order.</param>
/// <param name="Lost">Observations dropped by overflow since the previous drain. Non-zero means a delivery gap.</param>
public sealed record DrainedBatch<TObservation>(IReadOnlyList<TObservation> Observations, long Lost);

/// <summary>What a sealed subscription queue still held: nothing of it is delivered.</summary>
/// <param name="Lost">Observations dropped by overflow and not yet reported by a drain.</param>
/// <param name="Pending">Observations still queued, now discarded.</param>
public sealed record QueueSeal(long Lost, int Pending)
{
    /// <summary>Every observation the seal discarded or had already counted as dropped.</summary>
    public long Total => Lost + Pending;
}

/// <summary>
/// Isolated, bounded outbound queue of one subscription. <see cref="DeliveryMode.Latest"/> coalesces per stream;
/// <see cref="DeliveryMode.OnChange"/> keeps an observation only when its value (compared semantically, so <c>3</c> equals
/// <c>3.0</c> and object property order is irrelevant), availability, validity or quality flags (excluding duplicate) differ
/// from the last one accepted for that stream, seeded by the snapshot; <see cref="DeliveryMode.EveryObservation"/> keeps
/// every routed observation. Overflow drops the oldest item and counts it as lost (never silently). Each item records since
/// when its stream has been pending (for <see cref="DeliveryMode.Latest"/>, from the first of its coalesced observations)
/// so delivery can bound its delay from the oldest pending observation. <see cref="Seal"/> atomically stops admission and
/// returns everything outstanding, so a delivery gap can report every observation that will never be delivered.
/// </summary>
internal sealed class SubscriptionQueue<TKey, TObservation> where TKey : notnull
{
    private readonly Func<TObservation, TObservation, bool> differs;
    private readonly object sync = new();
    private readonly int capacity;
    private readonly DeliveryMode mode;
    private readonly TimeProvider time;
    private readonly LinkedList<Entry> fifo = new();
    private readonly Dictionary<TKey, LinkedListNode<Entry>> latestByStream = [];
    private readonly Dictionary<TKey, TObservation> lastAccepted = [];
    private readonly Channel<byte> signal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private long lost;
    private bool completed;

    public SubscriptionQueue(DeliveryMode mode, int capacity, TimeProvider time, Func<TObservation, TObservation, bool> differs)
    {
        this.differs = differs;
        this.mode = mode;
        this.capacity = capacity;
        this.time = time;
    }

    /// <summary>
    /// Since when the oldest pending observation has been waiting, or null when empty. In
    /// <see cref="DeliveryMode.Latest"/> a coalesced stream counts from its first pending observation, not its newest.
    /// </summary>
    public DateTimeOffset? OldestEnqueuedAt
    {
        get
        {
            lock (sync)
            {
                if (mode != DeliveryMode.Latest)
                {
                    return fifo.First?.Value.PendingSince;
                }

                DateTimeOffset? oldest = null;
                foreach (var entry in fifo)
                {
                    if (oldest is null || entry.PendingSince < oldest)
                    {
                        oldest = entry.PendingSince;
                    }
                }

                return oldest;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (sync)
            {
                return fifo.Count;
            }
        }
    }

    public void Enqueue(TKey stream, TObservation observation)
    {
        var overflow = false;
        lock (sync)
        {
            if (completed)
            {
                return;
            }

            if (mode == DeliveryMode.OnChange)
            {
                if (lastAccepted.TryGetValue(stream, out var previous) && !differs(previous, observation))
                {
                    return;
                }

                lastAccepted[stream] = observation;
            }

            var now = time.GetUtcNow();
            var pendingSince = now;
            if (mode == DeliveryMode.Latest && latestByStream.TryGetValue(stream, out var existing))
            {
                // Coalesce: keep the newest eligible state, at its newest position, pending since the stream first was.
                // Not a loss.
                pendingSince = existing.Value.PendingSince;
                fifo.Remove(existing);
            }
            else if (fifo.Count >= capacity)
            {
                var oldest = fifo.First!;
                fifo.RemoveFirst();
                if (mode == DeliveryMode.Latest)
                {
                    latestByStream.Remove(oldest.Value.Stream);
                }

                lost++;
                overflow = true;
            }

            var node = fifo.AddLast(new Entry(stream, observation, pendingSince));
            if (mode == DeliveryMode.Latest)
            {
                latestByStream[stream] = node;
            }
        }

        signal.Writer.TryWrite(0);
        if (overflow)
        {
            QueueMetrics.Overflow.Add(1);
        }
    }

    /// <summary>Seeds the <see cref="DeliveryMode.OnChange"/> comparison baseline with the states sent in the snapshot.</summary>
    public void SeedBaseline(IEnumerable<(TKey Stream, TObservation Observation)> states)
    {
        if (mode != DeliveryMode.OnChange)
        {
            return;
        }

        lock (sync)
        {
            foreach (var (stream, observation) in states)
            {
                lastAccepted[stream] = observation;
            }
        }
    }

    // Called before publication. Retained streams get no new snapshot, so preserve
    // their last eligible comparison value, including late transitions.
    public void InheritBaseline(SubscriptionQueue<TKey, TObservation> previous, IReadOnlySet<TKey> streams)
    {
        if (mode != DeliveryMode.OnChange)
        {
            return;
        }

        lock (previous.sync)
        {
            foreach (var (key, value) in previous.lastAccepted)
            {
                if (streams.Contains(key))
                {
                    lastAccepted[key] = value;
                }
            }
        }
    }

    public DrainedBatch<TObservation> Drain(int maxItems)
    {
        lock (sync)
        {
            var count = Math.Min(maxItems, fifo.Count);
            var items = new List<TObservation>(count);
            for (var i = 0; i < count; i++)
            {
                var node = fifo.First!;
                fifo.RemoveFirst();
                if (mode == DeliveryMode.Latest)
                {
                    latestByStream.Remove(node.Value.Stream);
                }

                items.Add(node.Value.Observation);
            }

            var dropped = lost;
            lost = 0;
            if (fifo.Count > 0)
            {
                signal.Writer.TryWrite(0);
            }

            return new DrainedBatch<TObservation>(items, dropped);
        }
    }

    /// <summary>
    /// Atomically stops admission for good and discards everything outstanding, returning what was lost. Later
    /// <see cref="Enqueue"/> calls are ignored and later drains are empty.
    /// </summary>
    public QueueSeal Seal()
    {
        QueueSeal seal;
        lock (sync)
        {
            if (completed)
            {
                return new QueueSeal(0, 0);
            }

            seal = new QueueSeal(lost, fifo.Count);
            completed = true;
            lost = 0;
            fifo.Clear();
            latestByStream.Clear();
            lastAccepted.Clear();
        }

        QueueMetrics.Shutdown.Add(1);
        if (seal.Pending > 0)
        {
            QueueMetrics.Discarded.Add(seal.Pending);
        }

        return seal;
    }

    public async ValueTask<bool> WaitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await signal.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ChannelClosedException)
        {
            return false;
        }
    }

    public void Complete()
    {
        Seal();
        signal.Writer.TryComplete();
    }

    private readonly record struct Entry(TKey Stream, TObservation Observation, DateTimeOffset PendingSince);
}
