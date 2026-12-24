using System.Text.Json;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Application.Live;

public abstract class SubscriptionRegistration(string connectionId, string subscriptionId, EffectiveDelivery delivery, int revision)
{
    public string ConnectionId { get; } = connectionId;
    public string SubscriptionId { get; } = subscriptionId;
    public EffectiveDelivery Delivery { get; } = delivery;
    public int Revision { get; } = revision;
    public bool IsClosed { get; private set; }
    public abstract QueueSeal Seal();

    internal void Close()
    {
        IsClosed = true;
        Complete();
    }

    internal abstract void Complete();
}

/// <summary>
/// A registered subscription owned by one connection. Observations admitted after the snapshot boundary are
/// queued here; observations at or before it are in the snapshot. Read it with <see cref="WaitAsync"/> and <see cref="Drain"/>.
/// </summary>
public abstract class LiveSubscription<TKey, TObservation> : SubscriptionRegistration where TKey : notnull
{
    private readonly SubscriptionQueue<TKey, TObservation> queue;

    private protected LiveSubscription(string connectionId, string subscriptionId, IReadOnlySet<TKey> streams,
        EffectiveDelivery delivery, int revision, int queueCapacity, TimeProvider time, Func<TObservation, TObservation, bool> differs)
        : base(connectionId, subscriptionId, delivery, revision)
    {
        Streams = streams;
        queue = new(delivery.Delivery, queueCapacity, time, differs);
    }

    public IReadOnlySet<TKey> Streams { get; }

    /// <summary>Queued, undelivered observations.</summary>
    public int PendingCount => queue.Count;

    /// <summary>
    /// Gateway time since which the oldest pending observation has waited (in <see cref="DeliveryMode.Latest"/>, since its
    /// stream first became pending), or null when nothing is pending.
    /// </summary>
    public DateTimeOffset? OldestPendingSince => queue.OldestEnqueuedAt;

    /// <summary>Waits until observations may be available. Returns false once the subscription is closed.</summary>
    public ValueTask<bool> WaitAsync(CancellationToken cancellationToken) => queue.WaitAsync(cancellationToken);

    /// <summary>Removes up to <paramref name="maxItems"/> queued observations.</summary>
    public DrainedBatch<TObservation> Drain(int maxItems) => queue.Drain(maxItems);

    /// <summary>
    /// Atomically and permanently stops admission to this subscription's queue and discards what it still holds. Used
    /// before a closing delivery gap, so the gap can count every observation that is never delivered.
    /// </summary>
    public override QueueSeal Seal() => queue.Seal();

    internal SubscriptionQueue<TKey, TObservation> Queue => queue;

    internal override void Complete() => queue.Complete();
}

public sealed class LiveSubscription : LiveSubscription<StreamKey, SignalObservation>
{
    internal LiveSubscription(string connectionId, string subscriptionId, IReadOnlySet<StreamKey> streams,
        EffectiveDelivery delivery, int revision, int capacity, TimeProvider time)
        : base(connectionId, subscriptionId, streams, delivery, revision, capacity, time, Differs) { }

    private static bool Differs(SignalObservation previous, SignalObservation next) =>
        previous.Availability != next.Availability ||
        previous.Validity != next.Validity ||
        (previous.Flags & ~ObservationFlags.Duplicate) != (next.Flags & ~ObservationFlags.Duplicate) ||
        previous.Value.HasValue != next.Value.HasValue ||
        (previous.Value is { } before && next.Value is { } after && !JsonElement.DeepEquals(before, after));
}

public sealed class LiveReportSubscription : LiveSubscription<ReportKey, ReportObservation>
{
    internal LiveReportSubscription(string connectionId, string subscriptionId, IReadOnlySet<ReportKey> streams,
        EffectiveDelivery delivery, int revision, int capacity, TimeProvider time)
        : base(connectionId, subscriptionId, streams, delivery, revision, capacity, time, Differs) { }

    private static bool Differs(ReportObservation previous, ReportObservation next) =>
        previous.Validity != next.Validity ||
        (previous.Flags & ~ObservationFlags.Duplicate) != (next.Flags & ~ObservationFlags.Duplicate) ||
        !JsonElement.DeepEquals(previous.Data, next.Data);
}
