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
