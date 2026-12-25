using Moav.Application.Catalog;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Execution;

namespace Moav.Application.Requests.Admission;

/// <summary>What the host currently offers to new work.</summary>
public interface IAdmissionEnvironment
{
    /// <summary>Configured adapter instance. Known even while the provider is down, so existing keys keep resolving.</summary>
    string AdapterInstanceId { get; }

    /// <summary>The registered operations, or null while no catalog is available.</summary>
    CompiledCatalog? Catalog { get; }

    /// <summary>True when the source can currently execute operations.</summary>
    bool CanExecute(string providerId);

    /// <summary>Current source connectivity. Adapters without a health port rely on CanExecute.</summary>
    bool IsConnected(string providerId) => true;
}

/// <summary>The part of request execution used by callers of the API.</summary>
public interface IRequestDispatch
{
    /// <summary>Wakes dispatch after new work was committed.</summary>
    void Signal();

    /// <summary>Cancels queued work, or asks cancellable running work to stop.</summary>
    Task<CancellationOutcome> CancelAsync(string requestId, CancellationToken cancellationToken);
}

/// <summary><see cref="IRequestDispatch"/> over a <see cref="RequestDispatcher"/>.</summary>
public sealed class DispatcherRequestDispatch(RequestDispatcher dispatcher) : IRequestDispatch
{
    /// <inheritdoc />
    public void Signal() => dispatcher.Signal();

    /// <inheritdoc />
    public Task<CancellationOutcome> CancelAsync(string requestId, CancellationToken cancellationToken) =>
        dispatcher.CancelAsync(requestId, cancellationToken);
}

/// <summary>Why a submission was not accepted (requests.md "Admission and idempotency").</summary>
public enum AdmissionFailure
{
    /// <summary>The envelope is malformed, has no key or exceeds an input limit.</summary>
    Malformed,

    /// <summary>The source registers no such operation.</summary>
    UnknownOperation,

    /// <summary>The operation version or the idempotency key conflicts.</summary>
    Conflict,

    /// <summary>The target, input or timeout does not satisfy the operation.</summary>
    Unprocessable,

    /// <summary>The pending limit is reached.</summary>
    Capacity,

    /// <summary>The provider or the ledger is unavailable.</summary>
    Unavailable,
}

/// <summary>A bounded rejection. Nothing was recorded.</summary>
/// <param name="Failure">Kind of failure.</param>
/// <param name="Code">Stable code from <see cref="Contracts.Errors.ErrorCodes"/>.</param>
/// <param name="Detail">Bounded explanation.</param>
/// <param name="Field">JSON Pointer of the offending envelope member, when there is one.</param>
/// <param name="CorrelationId">The caller's correlation ID, when the envelope could be read.</param>
public sealed record AdmissionRejection(
    AdmissionFailure Failure, string Code, string Detail, string? Field = null, string? CorrelationId = null);

/// <summary>Exactly one of a durable request or a rejection.</summary>
/// <param name="Request">The new or existing request.</param>
/// <param name="Replayed">The key already identified this submission.</param>
/// <param name="Rejection">Why nothing was accepted.</param>
public sealed record AdmissionOutcome(StoredRequest? Request, bool Replayed = false, AdmissionRejection? Rejection = null);
