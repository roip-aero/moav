using System.Collections.Immutable;
using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Requests;

namespace Moav.Application.Requests.Abstractions;

/// <summary>Everything needed to execute or recover accepted work, fixed at acceptance.</summary>
/// <param name="AdapterInstanceId">Adapter that accepted the work.</param>
/// <param name="CatalogRevision">Catalog revision at acceptance.</param>
/// <param name="SourceRevision">Source revision at acceptance.</param>
/// <param name="OperationFingerprint">
/// <see cref="Catalog.OperationPlan.Fingerprint"/> at acceptance. Recovery resumes work only when it still matches.
/// </param>
/// <param name="InputSchema">Pinned input schema.</param>
/// <param name="OutputSchema">Pinned output schema.</param>
/// <param name="Cancellable">The operation accepts cancellation while running.</param>
/// <param name="SupportsProgress">The operation may report progress.</param>
/// <param name="ConcurrencyKey">Work sharing this key shares slots and is dispatched in FIFO order.</param>
/// <param name="ConcurrencyLimit">Slots of the key.</param>
public sealed record RequestExecutionContext(
    string AdapterInstanceId,
    string CatalogRevision,
    string SourceRevision,
    string OperationFingerprint,
    OperationSchemaReference InputSchema,
    OperationSchemaReference OutputSchema,
    bool Cancellable,
    bool SupportsProgress,
    string ConcurrencyKey,
    int ConcurrencyLimit);

/// <summary>A validated submission offered for atomic admission.</summary>
/// <param name="RequestId">Identity assigned by the caller; ignored when the key already exists.</param>
/// <param name="Submission">The envelope.</param>
/// <param name="Fingerprint">Canonical fingerprint (contracts/fixtures/requests/README.md).</param>
/// <param name="Context">Execution context.</param>
/// <param name="AcceptedAt">Acceptance time.</param>
/// <param name="Deadline">Total deadline.</param>
public sealed record NewRequest(
    string RequestId,
    SubmitRequest Submission,
    string Fingerprint,
    RequestExecutionContext Context,
    DateTimeOffset AcceptedAt,
    DateTimeOffset Deadline);

/// <summary>A durable request.</summary>
/// <param name="Sequence">Acceptance order, positive and strictly increasing. Defines FIFO order.</param>
/// <param name="Detail">Public state.</param>
/// <param name="Context">Execution context.</param>
/// <param name="Fingerprint">Canonical fingerprint.</param>
public sealed record StoredRequest(long Sequence, RequestDetail Detail, RequestExecutionContext Context, string Fingerprint);

/// <summary>Result kind of an admission.</summary>
public enum AdmissionDisposition
{
    /// <summary>A new request was committed with its first event.</summary>
    Accepted,

    /// <summary>The key exists with the same fingerprint; the existing request is returned.</summary>
    Replayed,

    /// <summary>The key exists with a different fingerprint. Nothing changed.</summary>
    KeyConflict,

    /// <summary>The pending limit is reached. Nothing changed.</summary>
    CapacityExhausted,
}

/// <summary>Outcome of an admission.</summary>
/// <param name="Disposition">What happened.</param>
/// <param name="Request">The committed or existing request; null for conflict and capacity.</param>
/// <param name="Event">The first event, only when newly accepted.</param>
public sealed record AdmissionResult(AdmissionDisposition Disposition, StoredRequest? Request = null, RequestEvent? Event = null);

/// <summary>A revision-checked state change.</summary>
/// <param name="RequestId">Request to change.</param>
/// <param name="ExpectedRevision">Revision the caller observed.</param>
/// <param name="Status">New state. Moving to <see cref="RequestStatus.CancellationRequested"/> records its time.</param>
/// <param name="OccurredAt">Transition time.</param>
/// <param name="Result">Validated result, only for success. An explicit JSON null is stored as a result.</param>
/// <param name="Error">Failure detail.</param>
/// <param name="EffectUncertain">The underlying effect cannot be established.</param>
public sealed record RequestTransition(
    string RequestId,
    long ExpectedRevision,
    RequestStatus Status,
    DateTimeOffset OccurredAt,
    JsonElement? Result = null,
    RequestError? Error = null,
    bool EffectUncertain = false)
{
    /// <summary>Owned, immutable result.</summary>
    public JsonElement? Result { get; init => field = value?.Clone(); } = Result?.Clone();
}

/// <summary>A revision-checked progress update; state is unchanged.</summary>
public sealed record RequestProgressUpdate(string RequestId, long ExpectedRevision, RequestProgress Progress, DateTimeOffset OccurredAt);

/// <summary>Result kind of a revision-checked write.</summary>
public enum TransitionDisposition
{
    /// <summary>State and event were committed together.</summary>
    Committed,

    /// <summary>Another writer committed first. Nothing changed.</summary>
    RevisionConflict,

    /// <summary>The state machine forbids the change. Nothing changed.</summary>
    Forbidden,

    /// <summary>No such request.</summary>
    NotFound,
}

/// <summary>Outcome of a revision-checked write.</summary>
/// <param name="Disposition">What happened.</param>
/// <param name="Request">The request after the call; null when not found.</param>
/// <param name="Event">The committed event.</param>
public sealed record TransitionResult(TransitionDisposition Disposition, StoredRequest? Request = null, RequestEvent? Event = null);

/// <summary>What a handler reported after its request was already terminal. Never changes the request.</summary>
public sealed record LateEvidence(string RequestId, DateTimeOffset ObservedAt, string Code, string Detail);

/// <summary>Filters for request history. Supplied filters are combined with AND.</summary>
/// <param name="ApplicationId">Submitting application.</param>
/// <param name="ClientId">Submitting client.</param>
/// <param name="CorrelationId">Caller correlation.</param>
/// <param name="From">Inclusive lower bound on acceptance time.</param>
/// <param name="To">Exclusive upper bound on acceptance time.</param>
/// <param name="ProviderId">Source.</param>
/// <param name="OperationId">Operation.</param>
/// <param name="Status">Current state.</param>
/// <param name="Limit">Page size.</param>
/// <param name="Cursor">Opaque cursor of a previous page. Order is newest acceptance first and stable across tied times.</param>
public sealed record RequestQuery(
    string? ApplicationId = null,
    string? ClientId = null,
    string? CorrelationId = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    string? ProviderId = null,
    string? OperationId = null,
    RequestStatus? Status = null,
    int Limit = 100,
    string? Cursor = null);

/// <summary>A page of durable records.</summary>
public sealed record RequestLedgerPage<T>(ImmutableArray<T> Items, string? NextCursor);

/// <summary>The ledger cannot be read or written. Admission maps it to <c>LEDGER_UNAVAILABLE</c>.</summary>
public sealed class RequestLedgerUnavailableException : Exception
{
    /// <summary>Creates the exception.</summary>
    public RequestLedgerUnavailableException()
        : base("The request ledger is unavailable.")
    {
    }

    /// <summary>Creates the exception.</summary>
    public RequestLedgerUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public RequestLedgerUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
