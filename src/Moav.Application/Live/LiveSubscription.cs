using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Application.Live;

/// <summary>
/// A registered signal subscription owned by one connection. Observations admitted after the snapshot boundary are
/// queued here; observations at or before it are in the snapshot. Read it with <see cref="WaitAsync"/> and <see cref="Drain"/>.
/// </summary>
public sealed class LiveSubscription
{
    private readonly SubscriptionQueue queue;

    internal LiveSubscription(string connectionId, string subscriptionId, IReadOnlySet<StreamKey> streams, EffectiveDelivery delivery, int revision, int queueCapacity, TimeProvider time)
    {
        ConnectionId = connectionId;
        SubscriptionId = subscriptionId;
        Streams = streams;
        Delivery = delivery;
        Revision = revision;
        queue = new SubscriptionQueue(delivery.Delivery, queueCapacity, time);
    }

    /// <summary>Owning connection.</summary>
    public string ConnectionId { get; }

    /// <summary>Client-generated subscription ID, unique per connection.</summary>
    public string SubscriptionId { get; }

    /// <summary>Subscribed streams.</summary>
    public IReadOnlySet<StreamKey> Streams { get; }

    /// <summary>Effective delivery policy.</summary>
    public EffectiveDelivery Delivery { get; }

    /// <summary>Subscription revision.</summary>
    public int Revision { get; }

    /// <summary>Queued, undelivered observations.</summary>
    public int PendingCount => queue.Count;

    /// <summary>
    /// Gateway time since which the oldest pending observation has waited (in <see cref="DeliveryMode.Latest"/>, since its
    /// stream first became pending), or null when nothing is pending.
    /// </summary>
    public DateTimeOffset? OldestPendingSince => queue.OldestEnqueuedAt;

    /// <summary>True after unsubscribe or connection removal.</summary>
    public bool IsClosed { get; private set; }

    /// <summary>Waits until observations may be available. Returns false once the subscription is closed.</summary>
    public ValueTask<bool> WaitAsync(CancellationToken cancellationToken) => queue.WaitAsync(cancellationToken);

    /// <summary>Removes up to <paramref name="maxItems"/> queued observations.</summary>
    public DrainedBatch Drain(int maxItems) => queue.Drain(maxItems);

    /// <summary>
    /// Atomically and permanently stops admission to this subscription's queue and discards what it still holds. Used
    /// before a closing delivery gap, so the gap can count every observation that is never delivered.
    /// </summary>
    public QueueSeal Seal() => queue.Seal();

    internal SubscriptionQueue Queue => queue;

    internal void Close()
    {
        IsClosed = true;
        queue.Complete();
    }
}
