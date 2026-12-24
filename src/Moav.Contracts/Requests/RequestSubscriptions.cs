using System.Text.Json.Serialization;
using Moav.Contracts.Serialization;

namespace Moav.Contracts.Requests;

/// <summary>
/// Argument of <c>SubscribeRequests</c>. Exactly one filter is used: a non-empty <see cref="RequestIds"/>, a non-empty
/// <see cref="CorrelationIds"/>, or <see cref="All"/>.
/// </summary>
public sealed record SubscribeRequestsRequest(
    string SubscriptionId,
    IReadOnlyList<string>? RequestIds = null,
    IReadOnlyList<string>? CorrelationIds = null,
    bool All = false)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string>? RequestIds { get; init => field = Snapshot.OptionalList(value); } = Snapshot.OptionalList(RequestIds);

    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string>? CorrelationIds { get; init => field = Snapshot.OptionalList(value); } = Snapshot.OptionalList(CorrelationIds);
}

/// <summary>Acknowledgement of a request subscription. When not accepted nothing was registered.</summary>
public sealed record RequestSubscriptionAck(
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Generation,
    string SubscriptionId,
    bool Accepted,
    RequestError? Error = null);

/// <summary>
/// Lightweight notification of one committed revision. It carries no input or result; consumers reconcile by
/// <see cref="Revision"/> through REST.
/// </summary>
public sealed record RequestChanged(
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Generation,
    string SubscriptionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long BatchSequence,
    string RequestId,
    string OperationId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Revision,
    DateTimeOffset Timestamp,
    RequestStatus Status,
    bool HasResult,
    string? CorrelationId = null,
    RequestProgress? Progress = null);
