using System.Text.Json;
using System.Text.Json.Serialization;
using Moav.Contracts.Serialization;

namespace Moav.Contracts.Requests;

/// <summary>Lifecycle states (requests.md "Transitions").</summary>
public enum RequestStatus
{
    /// <summary>Durably accepted and not yet dispatched.</summary>
    Accepted,

    /// <summary>Execution may have begun.</summary>
    Running,

    /// <summary>Cooperative cancellation requested and not yet confirmed.</summary>
    CancellationRequested,

    /// <summary>Terminal: completed with a schema-valid result.</summary>
    Succeeded,

    /// <summary>Terminal: failed.</summary>
    Failed,

    /// <summary>Terminal: cancelled.</summary>
    Cancelled,

    /// <summary>Terminal: the total deadline passed.</summary>
    TimedOut,

    /// <summary>Terminal: the outcome cannot be established.</summary>
    Indeterminate,
}

/// <summary>Body of <c>POST /api/v1/requests</c>.</summary>
/// <param name="ProviderId">Originating source.</param>
/// <param name="OperationId">Operation to execute.</param>
/// <param name="OperationVersion">Registered operation version.</param>
/// <param name="IdempotencyKey">Required, at most 256 characters. Reuse it for every retry of one submission.</param>
/// <param name="Input">Operation input. An explicit JSON null is preserved.</param>
/// <param name="EntityId">Target entity, per the operation's target policy.</param>
/// <param name="CorrelationId">Caller correlation, used for filtering only.</param>
/// <param name="ApplicationId">Submitting application, used for filtering only.</param>
/// <param name="ClientId">Submitting client, used for filtering only.</param>
/// <param name="TimeoutMs">Total deadline from acceptance. Null uses the operation default.</param>
public sealed record SubmitRequest(
    string ProviderId,
    string OperationId,
    int OperationVersion,
    string IdempotencyKey,
    JsonElement Input,
    string? EntityId = null,
    string? CorrelationId = null,
    string? ApplicationId = null,
    string? ClientId = null,
    int? TimeoutMs = null)
{
    /// <summary>Immutable snapshot.</summary>
    [JsonRequired]
    public JsonElement Input { get; init => field = Snapshot.Json(value); } = Snapshot.Json(Input);
}

/// <summary>
/// Body of the <c>202 Accepted</c> response, sent with a <c>Location</c> header. An equivalent resubmission receives the same
/// identity with its current status and <see cref="Replayed"/> true. Acceptance never implies completion.
/// </summary>
public sealed record RequestAccepted(
    string RequestId,
    RequestStatus Status,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Revision,
    bool Replayed);

/// <summary>Optional progress of a running request.</summary>
/// <param name="Percent">Completion from 0 to 100.</param>
/// <param name="Stage">Short stage name.</param>
/// <param name="Message">Bounded human-readable message.</param>
public sealed record RequestProgress(int? Percent = null, string? Stage = null, string? Message = null);

/// <summary>A bounded structured failure.</summary>
/// <param name="Code">Stable code from <see cref="Errors.ErrorCodes"/> or a provider-specific code.</param>
/// <param name="Message">Bounded explanation without stack traces.</param>
public sealed record RequestError(string Code, string Message);

/// <summary>The immutable outcome of a terminal request.</summary>
/// <param name="CompletedAt">Time of the terminal transition.</param>
/// <param name="EffectUncertain">The underlying effect may or may not have happened.</param>
/// <param name="Result">Present only for success. An explicit JSON null is a result and differs from a missing property.</param>
/// <param name="Error">Failure detail.</param>
public sealed record RequestOutcome(
    [property: JsonRequired] DateTimeOffset CompletedAt,
    [property: JsonRequired] bool EffectUncertain,
    JsonElement? Result = null,
    RequestError? Error = null)
{
    /// <summary>Immutable snapshot.</summary>
    [JsonConverter(typeof(NullPreservingJsonElementConverter))]
    public JsonElement? Result { get; init => field = Snapshot.OptionalJson(value); } = Snapshot.OptionalJson(Result);
}

/// <summary>Authoritative detail: <c>GET /requests/{requestId}</c> and the response to <c>POST /requests/{requestId}/cancel</c>.</summary>
public sealed record RequestDetail(
    string RequestId,
    string ProviderId,
    string OperationId,
    int OperationVersion,
    RequestStatus Status,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Revision,
    DateTimeOffset AcceptedAt,
    DateTimeOffset Deadline,
    DateTimeOffset UpdatedAt,
    JsonElement Input,
    string? EntityId = null,
    string? CorrelationId = null,
    string? ApplicationId = null,
    string? ClientId = null,
    RequestProgress? Progress = null,
    DateTimeOffset? CancellationRequestedAt = null,
    RequestOutcome? Outcome = null)
{
    /// <summary>Immutable snapshot.</summary>
    [JsonRequired]
    public JsonElement Input { get; init => field = Snapshot.Json(value); } = Snapshot.Json(Input);
}

/// <summary>An item of <c>GET /requests</c>. Input and result bodies are read from the detail.</summary>
public sealed record RequestSummary(
    string RequestId,
    string ProviderId,
    string OperationId,
    int OperationVersion,
    RequestStatus Status,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Revision,
    DateTimeOffset AcceptedAt,
    DateTimeOffset UpdatedAt,
    bool HasResult,
    string? EntityId = null,
    string? CorrelationId = null,
    string? ApplicationId = null,
    string? ClientId = null);

/// <summary>One committed revision: an item of <c>GET /requests/{requestId}/events</c>. The first event has revision 1.</summary>
public sealed record RequestEvent(
    string RequestId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Revision,
    RequestStatus Status,
    DateTimeOffset Timestamp,
    bool HasResult,
    RequestProgress? Progress = null,
    RequestError? Error = null);
