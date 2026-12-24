using Moav.Client;

namespace Moav.Examples.Bff.Subscriptions;

/// <summary>What one item of a shared subscription's queue tells its consumer.</summary>
public enum SharedEventKind
{
    /// <summary>The initialization boundary: current state. The batches that follow build on it.</summary>
    Snapshot,

    /// <summary>One upstream batch.</summary>
    Batch,

    /// <summary>The upstream connection was lost. What was delivered so far is stale.</summary>
    Interrupted,

    /// <summary>
    /// The upstream was restored. Continuity with earlier items is not guaranteed; <c>Snapshot</c> is the new boundary when
    /// the SDK provided one.
    /// </summary>
    Resumed,

    /// <summary>A historical backfill finished; <c>Recovery</c> says whether it was complete.</summary>
    RecoveryCompleted,
}

/// <summary>One queued item. Payloads are the immutable SDK types and are shared between consumers.</summary>
public sealed record SharedEvent<TSnapshot, TBatch>(
    SharedEventKind Kind,
    TSnapshot? Snapshot = null,
    TBatch? Batch = null,
    RecoveryOutcome? Recovery = null)
    where TSnapshot : class
    where TBatch : class;

/// <summary>
/// The local gap of a consumer that read too slowly: its queue filled up and its lease was closed. Items queued before the
/// gap stay readable in order. Acquire again to resume.
/// </summary>
public sealed class SharedSubscriptionOverflowException(int capacity)
    : Exception($"The consumer queue of {capacity} items is full; this shared subscription lease was closed.")
{
    /// <summary>Capacity of the queue that overflowed.</summary>
    public int Capacity { get; } = capacity;
}

/// <summary>Settings of a <see cref="SharedSubscriptionManager"/>.</summary>
public sealed record SharedSubscriptionManagerOptions
{
    /// <summary>
    /// Items each consumer may have queued. Half of it (at least one) bounds the items retained to initialize late consumers.
    /// </summary>
    public int QueueCapacity { get; init; } = 256;
}
