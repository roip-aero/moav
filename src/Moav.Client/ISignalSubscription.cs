using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;

namespace Moav.Client;

/// <summary>Lifecycle of a subscription handle (sdk.md "Handle states"). Recovery after reconnect is a later milestone.</summary>
public enum SubscriptionStatus
{
    /// <summary>Requested; the gateway has not acknowledged it yet. Never observed on a returned handle.</summary>
    Pending,

    /// <summary>Accepted; the snapshot is being received. Never observed on a returned handle.</summary>
    Initializing,

    /// <summary>Accepted and receiving live batches.</summary>
    Live,

    /// <summary>
    /// The real-time connection was lost; the gateway released the subscription with the connection. Buffered batches stay
    /// readable, then readers wait. Not terminal: when the connection is re-established and still compatible the handle
    /// becomes <see cref="Faulted"/> with a <see cref="MoavConnectionException"/> (subscriptions are not restored in this
    /// version; subscribe again), when the gateway is no longer compatible it becomes <see cref="Faulted"/> with a
    /// <see cref="MoavCompatibilityException"/>, and on <see cref="ICommunicationClient.DisconnectAsync"/> or disposal it
    /// becomes <see cref="Closed"/>.
    /// </summary>
    Interrupted,

    /// <summary>Terminal: released by <see cref="IAsyncDisposable.DisposeAsync"/>, unsubscribe, disconnect or client disposal.</summary>
    Closed,

    /// <summary>
    /// Terminal: the subscription failed; <see cref="ISignalSubscription.Failure"/> says why. A
    /// <see cref="MoavSubscriptionException"/> with <see cref="MoavSubscriptionException.DeliveryGapCode"/> (the gateway lost
    /// observations and closed it) or <see cref="MoavSubscriptionException.BufferOverflowCode"/> (the local buffer overflowed
    /// under <see cref="SubscriptionOverflowPolicy.Fault"/>) or <see cref="MoavSubscriptionException.ProtocolErrorCode"/> (a
    /// missing or contradictory acknowledgement, or an invalid snapshot; the subscription was released); a
    /// <see cref="MoavConnectionException"/> (the connection was lost
    /// and the subscription not restored); or a <see cref="MoavCompatibilityException"/> (the gateway came back incompatible).
    /// Subscribe again to resume.
    /// </summary>
    Faulted,
}

/// <summary>Current state captured by the gateway at the snapshot boundary of one subscription.</summary>
/// <param name="GatewaySessionId">Gateway runtime session.</param>
/// <param name="Generation">Connection generation.</param>
/// <param name="SubscriptionRevision">Subscription revision.</param>
/// <param name="BoundarySequence">Ingestion sequence of the boundary. Live batches contain only later admissions.</param>
/// <param name="States">Current state of every subscribed stream, in gateway order, from all snapshot chunks.</param>
public sealed record SignalSnapshot(
    string GatewaySessionId,
    long Generation,
    int SubscriptionRevision,
    long BoundarySequence,
    IReadOnlyList<CurrentSignalState> States);

/// <summary>
/// Handle of one live signal subscription. Batches are buffered per handle in a bounded buffer of
/// <see cref="BufferCapacity"/> batches; when the consumer falls behind, <see cref="OverflowPolicy"/> applies.
/// Dispose the handle to release the subscription on the gateway. Thread-safe.
/// </summary>
public interface ISignalSubscription : IAsyncDisposable
{
    /// <summary>Connection-scoped subscription ID.</summary>
    string SubscriptionId { get; }

    /// <summary>Requested streams.</summary>
    IReadOnlyList<StreamKey> Streams { get; }

    /// <summary>
    /// The gateway's acknowledgement (session, generation, revision, effective policy), from the <c>SubscriptionAck</c> event and
    /// confirmed by the subscribe result.
    /// </summary>
    SubscriptionAck Ack { get; }

    /// <summary>Effective delivery policy after gateway limits and defaults.</summary>
    EffectiveDelivery? Effective { get; }

    /// <summary>
    /// The complete snapshot when one was requested; null otherwise. Always complete when the handle is returned.
    /// </summary>
    SignalSnapshot? Snapshot { get; }

    /// <summary>Current status.</summary>
    SubscriptionStatus Status { get; }

    /// <summary>Why the handle became <see cref="SubscriptionStatus.Interrupted"/> or <see cref="SubscriptionStatus.Faulted"/>.</summary>
    Exception? Failure { get; }

    /// <summary>Completes when the handle reaches a terminal status: successfully when closed, faulted with <see cref="Failure"/> otherwise.</summary>
    Task Completion { get; }

    /// <summary>Raised on the thread pool after <see cref="Status"/> changed. Read <see cref="Status"/> for the current value.</summary>
    event EventHandler? StatusChanged;

    /// <summary>
    /// Events discarded by envelope validation: a gateway session, generation, subscription ID or revision that differs from
    /// the accepted acknowledgement, a snapshot chunk with a different boundary, a stale or repeated batch sequence, a batch
    /// before the snapshot completed, or an observation of a stream the subscription did not select. Diagnostic.
    /// </summary>
    long DiscardedEvents { get; }

    /// <summary>Capacity of the receive buffer in batches.</summary>
    int BufferCapacity { get; }

    /// <summary>What happens when the receive buffer is full.</summary>
    SubscriptionOverflowPolicy OverflowPolicy { get; }

    /// <summary>Batches discarded under <see cref="SubscriptionOverflowPolicy.DropOldest"/> because the consumer fell behind.</summary>
    long DroppedBatches { get; }

    /// <summary>Forward gaps between accepted batch sequences, independent of local drops and gateway loss counts.</summary>
    long Discontinuities { get; }

    /// <summary>Observations the gateway reported lost in <c>DeliveryGap</c> events (gateway-side loss).</summary>
    long LostObservations { get; }

    /// <summary>
    /// The last <c>DeliveryGap</c> the gateway reported, or null. When its <see cref="DeliveryGap.Closed"/> is true the gateway
    /// closed the subscription: the handle is <see cref="SubscriptionStatus.Faulted"/> with a <see cref="MoavSubscriptionException"/>
    /// of code <see cref="MoavSubscriptionException.DeliveryGapCode"/>, and the caller must subscribe again (with a snapshot).
    /// A non-closing gap faults the handle with <see cref="MoavSubscriptionException.ProtocolErrorCode"/> and the SDK
    /// releases the registration. Subscribe again with a snapshot in either case.
    /// </summary>
    DeliveryGap? LastDeliveryGap { get; }

    /// <summary>
    /// Yields live batches in arrival order, beginning with any batches buffered before the call. Enumeration ends when the
    /// handle is closed and throws <see cref="Failure"/> once the batches buffered before a fault were read. Cancellation is
    /// checked before every batch. Concurrent readers compete for batches.
    /// </summary>
    IAsyncEnumerable<SignalBatch> ReadAllAsync(CancellationToken cancellationToken = default);
}
