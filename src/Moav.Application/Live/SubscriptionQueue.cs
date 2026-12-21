using System.Text.Json;
using System.Threading.Channels;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Application.Live;

/// <summary>Items drained from a subscription queue.</summary>
/// <param name="Observations">Observations in admission order.</param>
/// <param name="Lost">Observations dropped by overflow since the previous drain. Non-zero means a delivery gap.</param>
public sealed record DrainedBatch(IReadOnlyList<SignalObservation> Observations, long Lost);

/// <summary>
/// Isolated, bounded outbound queue of one subscription. <see cref="DeliveryMode.Latest"/> coalesces per stream;
/// <see cref="DeliveryMode.OnChange"/> keeps an observation only when its value (compared semantically, so <c>3</c> equals
/// <c>3.0</c> and object property order is irrelevant), availability, validity or quality flags (excluding duplicate) differ
/// from the last one accepted for that stream, seeded by the snapshot; <see cref="DeliveryMode.EveryObservation"/> keeps
/// every routed observation. Overflow drops the oldest item and counts it as lost (never silently). Each item records its
/// enqueue time so delivery can bound batching delay from the oldest pending observation.
/// </summary>
internal sealed class SubscriptionQueue
{
    private readonly object sync = new();
    private readonly int capacity;
    private readonly DeliveryMode mode;
    private readonly TimeProvider time;
    private readonly LinkedList<Entry> fifo = new();
    private readonly Dictionary<StreamKey, LinkedListNode<Entry>> latestByStream = [];
    private readonly Dictionary<StreamKey, SignalObservation> lastAccepted = [];
    private readonly Channel<byte> signal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private long lost;
    private bool completed;

    public SubscriptionQueue(DeliveryMode mode, int capacity, TimeProvider time)
    {
        this.mode = mode;
        this.capacity = capacity;
        this.time = time;
    }

    /// <summary>
    /// Enqueue time of the oldest pending observation, or null when empty. Exact for FIFO modes; in
    /// <see cref="DeliveryMode.Latest"/> a coalesced stream counts from its newest observation.
    /// </summary>
    public DateTimeOffset? OldestEnqueuedAt
    {
        get
        {
            lock (sync)
            {
                return fifo.First?.Value.EnqueuedAt;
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

    public void Enqueue(StreamKey stream, SignalObservation observation)
    {
        lock (sync)
        {
            if (completed)
            {
                return;
            }

            if (mode == DeliveryMode.OnChange)
            {
                if (lastAccepted.TryGetValue(stream, out var previous) && !Differs(previous, observation))
                {
                    return;
                }

                lastAccepted[stream] = observation;
            }

            if (mode == DeliveryMode.Latest && latestByStream.TryGetValue(stream, out var existing))
            {
                // Coalesce: keep the newest eligible state, at its newest position. Not a loss.
                fifo.Remove(existing);
            }
            else if (fifo.Count >= capacity)
            {
                var oldest = fifo.First!;
                fifo.RemoveFirst();
                if (mode == DeliveryMode.Latest)
                {
                    latestByStream.Remove(Key(oldest.Value.Observation));
                }

                lost++;
            }

            var node = fifo.AddLast(new Entry(observation, time.GetUtcNow()));
            if (mode == DeliveryMode.Latest)
            {
                latestByStream[stream] = node;
            }
        }

        signal.Writer.TryWrite(0);
    }

    /// <summary>Seeds the <see cref="DeliveryMode.OnChange"/> comparison baseline with the states sent in the snapshot.</summary>
    public void SeedBaseline(IEnumerable<(StreamKey Stream, SignalObservation Observation)> states)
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

    public DrainedBatch Drain(int maxItems)
    {
        lock (sync)
        {
            var count = Math.Min(maxItems, fifo.Count);
            var items = new List<SignalObservation>(count);
            for (var i = 0; i < count; i++)
            {
                var node = fifo.First!;
                fifo.RemoveFirst();
                if (mode == DeliveryMode.Latest)
                {
                    latestByStream.Remove(Key(node.Value.Observation));
                }

                items.Add(node.Value.Observation);
            }

            var dropped = lost;
            lost = 0;
            if (fifo.Count > 0)
            {
                signal.Writer.TryWrite(0);
            }

            return new DrainedBatch(items, dropped);
        }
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
        lock (sync)
        {
            completed = true;
            fifo.Clear();
            latestByStream.Clear();
            lastAccepted.Clear();
        }

        signal.Writer.TryComplete();
    }

    private static bool Differs(SignalObservation previous, SignalObservation next) =>
        previous.Availability != next.Availability ||
        previous.Validity != next.Validity ||
        (previous.Flags & ~ObservationFlags.Duplicate) != (next.Flags & ~ObservationFlags.Duplicate) ||
        previous.Value.HasValue != next.Value.HasValue ||
        (previous.Value is { } before && next.Value is { } after && !JsonElement.DeepEquals(before, after));

    private static StreamKey Key(SignalObservation o) => new(o.ProviderId, o.EntityId, o.SignalId);

    private readonly record struct Entry(SignalObservation Observation, DateTimeOffset EnqueuedAt);
}
