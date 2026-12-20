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
    /// Terminal in this version: the real-time connection was lost. The gateway released the subscription with the connection,
    /// and it is not restored after automatic reconnect. Subscribe again once <see cref="ICommunicationClient.Status"/> is
    /// <see cref="ConnectionStatus.Connected"/>.
    /// </summary>
    Interrupted,

    /// <summary>Terminal: released by <see cref="IAsyncDisposable.DisposeAsync"/>, unsubscribe, disconnect or client disposal.</summary>
    Closed,

    /// <summary>
    /// Terminal: the subscription failed. <see cref="ISignalSubscription.Failure"/> is a <see cref="MoavSubscriptionException"/>
    /// whose code says why: <see cref="MoavSubscriptionException.DeliveryGapCode"/> (the gateway lost observations and closed
    /// it) or <see cref="MoavSubscriptionException.BufferOverflowCode"/> (the local buffer overflowed under
    /// <see cref="SubscriptionOverflowPolicy.Fault"/>). Subscribe again to resume.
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

    /// <summary>The gateway's acknowledgement (session, generation, revision, effective policy).</summary>
    SubscriptionAck Ack { get; }

    /// <summary>Effective delivery policy after gateway limits and defaults.</summary>
    EffectiveDelivery? Effective { get; }

    /// <summary>
    /// The complete snapshot when one was requested; null otherwise. Always complete when the handle is returned, because
    /// the gateway sends the snapshot before acknowledging.
    /// </summary>
    SignalSnapshot? Snapshot { get; }

    /// <summary>Current status.</summary>
    SubscriptionStatus Status { get; }

    /// <summary>Why the handle became <see cref="SubscriptionStatus.Interrupted"/> or <see cref="SubscriptionStatus.Faulted"/>.</summary>
    Exception? Failure { get; }

    /// <summary>Completes when the handle reaches a terminal status: successfully when closed, faulted with <see cref="Failure"/> otherwise.</summary>
    Task Completion { get; }

    /// <summary>Capacity of the receive buffer in batches.</summary>
    int BufferCapacity { get; }

    /// <summary>What happens when the receive buffer is full.</summary>
    SubscriptionOverflowPolicy OverflowPolicy { get; }

    /// <summary>Batches discarded under <see cref="SubscriptionOverflowPolicy.DropOldest"/> because the consumer fell behind.</summary>
    long DroppedBatches { get; }

    /// <summary>Observations the gateway reported lost in <c>DeliveryGap</c> events (gateway-side loss).</summary>
    long LostObservations { get; }

    /// <summary>
    /// The last <c>DeliveryGap</c> the gateway reported, or null. When its <see cref="DeliveryGap.Closed"/> is true the gateway
    /// closed the subscription: the handle is <see cref="SubscriptionStatus.Faulted"/> with a <see cref="MoavSubscriptionException"/>
    /// of code <see cref="MoavSubscriptionException.DeliveryGapCode"/>, and the caller must subscribe again (with a snapshot).
    /// </summary>
    DeliveryGap? LastDeliveryGap { get; }

    /// <summary>
    /// Yields live batches in arrival order, beginning with any batches buffered before the call. Enumeration ends when the
    /// handle is closed and throws <see cref="MoavConnectionException"/> (interrupted) or <see cref="MoavSubscriptionException"/>
    /// (faulted) once the batches buffered before the failure were read. Concurrent readers compete for batches.
    /// </summary>
    IAsyncEnumerable<SignalBatch> ReadAllAsync(CancellationToken cancellationToken = default);
}
