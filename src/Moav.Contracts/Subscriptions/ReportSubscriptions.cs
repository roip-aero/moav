using System.Text.Json.Serialization;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;

namespace Moav.Contracts.Subscriptions;

/// <summary>Complete selection and policy for SubscribeReports.</summary>
public sealed record SubscribeReportsRequest(
    string SubscriptionId,
    IReadOnlyList<ReportKey> Streams,
    DeliveryMode Delivery = DeliveryMode.EveryObservation,
    int? IntervalMs = null,
    QualityPolicy QualityPolicy = QualityPolicy.AllObservations,
    bool IncludeSnapshot = true)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<ReportKey> Streams { get; init => field = Snapshot.List(value); } = Snapshot.List(Streams);
}

/// <summary>Complete selection and policy for UpdateSignalSubscription.</summary>
public sealed record UpdateSignalSubscriptionRequest(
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

/// <summary>Complete selection and policy for UpdateReportSubscription.</summary>
public sealed record UpdateReportSubscriptionRequest(
    string SubscriptionId,
    IReadOnlyList<ReportKey> Streams,
    DeliveryMode Delivery = DeliveryMode.EveryObservation,
    int? IntervalMs = null,
    QualityPolicy QualityPolicy = QualityPolicy.AllObservations,
    bool IncludeSnapshot = true)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<ReportKey> Streams { get; init => field = Snapshot.List(value); } = Snapshot.List(Streams);
}

public sealed record ReportStreamRejection(ReportKey Stream, string Code, string Detail);

/// <summary>
/// Acknowledgement of a subscribe request. Invalid selections are rejected atomically: when <see cref="Accepted"/> is
/// false nothing was registered and <see cref="Rejections"/> lists every invalid stream.
/// </summary>
public sealed record ReportSubscriptionAck(
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Generation,
    string SubscriptionId,
    int Revision,
    bool Accepted,
    EffectiveDelivery? Effective,
    IReadOnlyList<ReportStreamRejection> Rejections)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<ReportStreamRejection> Rejections { get; init => field = Snapshot.List(value); } = Snapshot.List(Rejections);
}

/// <summary>A chunk of current state captured at snapshot boundary <see cref="BoundarySequence"/>.</summary>
public sealed record ReportSnapshotChunk(
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Generation,
    string SubscriptionId,
    int SubscriptionRevision,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long BoundarySequence,
    IReadOnlyList<CurrentReportState> States)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<CurrentReportState> States { get; init => field = Snapshot.List(value); } = Snapshot.List(States);
}

public sealed record ReportBatch(
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Generation,
    string SubscriptionId,
    int SubscriptionRevision,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long BatchSequence,
    IReadOnlyList<ReportObservation> Observations)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<ReportObservation> Observations { get; init => field = Snapshot.List(value); } = Snapshot.List(Observations);
}
