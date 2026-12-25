using System.Text.Json.Serialization;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;

namespace Moav.Contracts.Subscriptions;

/// <summary>Delivery modes for a subscription (api.md "SignalR").</summary>
public enum DeliveryMode
{
    /// <summary>Every eligible occurrence. Report default.</summary>
    EveryObservation,

    /// <summary>Value, availability or relevant quality transitions.</summary>
    OnChange,

    /// <summary>Coalesced eligible current state at an interval. Signal default, every 100 ms.</summary>
    Latest,
}

/// <summary>Which observations a subscription receives.</summary>
public enum QualityPolicy
{
    /// <summary>Every eligible observation, including flagged ones.</summary>
    AllObservations,

    /// <summary>Eligible observations excluding duplicates.</summary>
    ExcludeDuplicates,

    /// <summary>Eligible, non-null, non-duplicate measurements.</summary>
    ValidMeasurements,
}

/// <summary>Hub method names and server-to-client event names for <c>/hubs/v1/communication</c>.</summary>
public static class HubNames
{
    public const string SubscribeHealth = "SubscribeHealth";
    public const string HealthChanged = "HealthChanged";
    public const string SubscribeReports = "SubscribeReports";
    public const string UpdateSignalSubscription = "UpdateSignalSubscription";
    public const string UpdateReportSubscription = "UpdateReportSubscription";
    public const string ReportBatch = "ReportBatch";

    /// <summary>Client-to-server: subscribe to request lifecycle changes.</summary>
    public const string SubscribeRequests = "SubscribeRequests";

    /// <summary>Server-to-client: acknowledgement of a request subscription, sent before any <see cref="RequestChanged"/>.</summary>
    public const string RequestSubscriptionAck = "RequestSubscriptionAck";

    /// <summary>Server-to-client: a committed request revision.</summary>
    public const string RequestChanged = "RequestChanged";

    /// <summary>Hub route.</summary>
    public const string Route = "/hubs/v1/communication";

    /// <summary>Client-to-server: subscribe to explicit signal streams.</summary>
    public const string SubscribeSignals = "SubscribeSignals";

    /// <summary>Client-to-server: release a subscription.</summary>
    public const string Unsubscribe = "Unsubscribe";

    /// <summary>Server-to-client: chunk of current state captured at the snapshot boundary.</summary>
    public const string Snapshot = "Snapshot";

    /// <summary>Server-to-client: snapshot boundary reached; buffered and live batches follow.</summary>
    public const string SnapshotComplete = "SnapshotComplete";

    /// <summary>Server-to-client: batch of signal observations.</summary>
    public const string SignalBatch = "SignalBatch";

    /// <summary>
    /// Server-to-client: acknowledgement of an accepted subscription, sent before any <see cref="Snapshot"/> or
    /// <see cref="SignalBatch"/> of that subscription. The invocation result carries the same acknowledgement.
    /// </summary>
    public const string SubscriptionAck = "SubscriptionAck";

    /// <summary>Server-to-client: observations of a subscription were lost; the subscription is closed (see <see cref="Subscriptions.DeliveryGap"/>).</summary>
    public const string DeliveryGap = "DeliveryGap";
}

/// <summary>Request to subscribe to an explicit list of signal streams. Executable filters are never accepted.</summary>
/// <param name="SubscriptionId">Client-generated, connection-scoped ID.</param>
/// <param name="Streams">Explicit signal stream keys. The SDK resolves categories and tags before sending.</param>
/// <param name="Delivery">Delivery mode. Defaults to <see cref="DeliveryMode.Latest"/> for signals.</param>
/// <param name="IntervalMs">Coalescing interval for <see cref="DeliveryMode.Latest"/>.</param>
/// <param name="QualityPolicy">Quality policy.</param>
/// <param name="IncludeSnapshot">Send current state before live batches.</param>
public sealed record SubscribeSignalsRequest(
    string SubscriptionId,
    IReadOnlyList<StreamKey> Streams,
    DeliveryMode Delivery = DeliveryMode.Latest,
    int? IntervalMs = null,
    QualityPolicy QualityPolicy = QualityPolicy.AllObservations,
    bool IncludeSnapshot = true)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<StreamKey> Streams { get; init => field = Snapshot.List(value); } = Snapshot.List(Streams);
}

/// <summary>Reason a stream in a subscription request was rejected.</summary>
/// <param name="Stream">The rejected stream.</param>
/// <param name="Code">Stable error code from <see cref="Errors.ErrorCodes"/>.</param>
/// <param name="Detail">Human-readable explanation.</param>
public sealed record StreamRejection(StreamKey Stream, string Code, string Detail);

/// <summary>Effective delivery policy after gateway limits and defaults were applied.</summary>
public sealed record EffectiveDelivery(DeliveryMode Delivery, int? IntervalMs, QualityPolicy QualityPolicy, bool IncludeSnapshot);

/// <summary>
/// Acknowledgement of a subscribe request. Invalid selections are rejected atomically: when <see cref="Accepted"/> is
/// false nothing was registered and <see cref="Rejections"/> lists every invalid stream.
/// </summary>
public sealed record SubscriptionAck(
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Generation,
    string SubscriptionId,
    int Revision,
    bool Accepted,
    EffectiveDelivery? Effective,
    IReadOnlyList<StreamRejection> Rejections)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<StreamRejection> Rejections { get; init => field = Snapshot.List(value); } = Snapshot.List(Rejections);
}

/// <summary>A chunk of current state captured at snapshot boundary <see cref="BoundarySequence"/>.</summary>
public sealed record SnapshotChunk(
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Generation,
    string SubscriptionId,
    int SubscriptionRevision,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long BoundarySequence,
    IReadOnlyList<CurrentSignalState> States)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<CurrentSignalState> States { get; init => field = Snapshot.List(value); } = Snapshot.List(States);
}

/// <summary>Marks the end of the snapshot. Batches that follow contain only observations admitted after the boundary.</summary>
public sealed record SnapshotComplete(
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Generation,
    string SubscriptionId,
    int SubscriptionRevision,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long BoundarySequence);

/// <summary>
/// A batch of signal observations for one subscription. <see cref="BatchSequence"/> increases by one per batch within a
/// generation, so consumers can detect discontinuities. Global ingestion sequence gaps alone do not prove loss.
/// </summary>
public sealed record SignalBatch(
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Generation,
    string SubscriptionId,
    int SubscriptionRevision,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long BatchSequence,
    IReadOnlyList<SignalObservation> Observations)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<SignalObservation> Observations { get; init => field = Snapshot.List(value); } = Snapshot.List(Observations);
}

/// <summary>
/// Reports that observations of a subscription were lost (for example its bounded outbound queue overflowed). No batch
/// covers the lost observations. In API v1.0 the gateway then closes the subscription: the client must subscribe again,
/// normally with a snapshot, to reinitialize. Loss is never silent.
/// </summary>
/// <param name="GatewaySessionId">Gateway runtime session.</param>
/// <param name="Generation">Connection generation.</param>
/// <param name="SubscriptionId">Affected subscription.</param>
/// <param name="SubscriptionRevision">Subscription revision.</param>
/// <param name="AfterBatchSequence">Last batch sequence delivered before the gap (0 when none).</param>
/// <param name="Lost">Number of observations known to be lost.</param>
/// <param name="Reason">Stable reason, e.g. <c>queueOverflow</c>.</param>
/// <param name="Closed">True when the gateway closed the subscription because of the gap.</param>
public sealed record DeliveryGap(
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Generation,
    string SubscriptionId,
    int SubscriptionRevision,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long AfterBatchSequence,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Lost,
    string Reason,
    bool Closed);
