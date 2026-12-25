using System.Runtime.CompilerServices;
using Moav.Application.Catalog;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Execution;
using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Application.Requests.Admission;

/// <summary>
/// Idempotent admission: validates the envelope, resolves an existing key, and only then checks the registry, target, schema,
/// availability and capacity of new work. A request is acknowledged only after the ledger committed it.
/// </summary>
public sealed class RequestAdmissionService(
    IRequestAdmissionStore store,
    IAdmissionEnvironment environment,
    IRequestDispatch dispatch,
    IRequestNotifications notifications,
    TimeProvider time,
    RequestExecutionOptions options)
{
    // Associate the clock with the individual offer through forwarding stores. Direct ledger
    // callers can still supply fixed timestamps, e.g. when seeding recovery scenarios.
    private static readonly ConditionalWeakTable<NewRequest, TimeProvider> Clocks = new();

    /// <summary>Stamp a validated offer once key and capacity checks have passed inside the writer transaction.</summary>
    public static NewRequest StampAcceptance(NewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Clocks.TryGetValue(request, out var clock))
        {
            return request;
        }

        var accepted = clock.GetUtcNow();
        return request with { AcceptedAt = accepted, Deadline = accepted + (request.Deadline - request.AcceptedAt) };
    }

    /// <summary>Accepts, replays or rejects the submission in <paramref name="body"/>.</summary>
    public async Task<AdmissionOutcome> SubmitAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        if (!SubmissionEnvelope.TryRead(body, environment.AdapterInstanceId, out var submission, out var fingerprint, out var invalid))
        {
            return new(null, Rejection: invalid);
        }

        try
        {
            if (await store.FindByKeyAsync(submission.IdempotencyKey, cancellationToken).ConfigureAwait(false) is { } existing)
            {
                return string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal)
                    ? new(existing, Replayed: true)
                    : KeyConflict(submission);
            }

            return await AdmitAsync(submission, fingerprint, cancellationToken).ConfigureAwait(false);
        }
        catch (RequestLedgerUnavailableException)
        {
            return Reject(submission, AdmissionFailure.Unavailable, ErrorCodes.LedgerUnavailable, "The request ledger is unavailable.");
        }
    }

    private async Task<AdmissionOutcome> AdmitAsync(SubmitRequest submission, string fingerprint, CancellationToken cancellationToken)
    {
        if (environment.Catalog is not { } catalog)
        {
            return ProviderUnavailable(submission);
        }

        if (!catalog.TryGetOperation(submission.ProviderId, submission.OperationId, out var plan))
        {
            return Reject(submission, AdmissionFailure.UnknownOperation, ErrorCodes.UnknownOperation,
                "The source registers no such operation.", "/operationId");
        }

        var descriptor = plan.Descriptor;
        if (descriptor.Version != submission.OperationVersion)
        {
            return Reject(submission, AdmissionFailure.Conflict, ErrorCodes.OperationVersionConflict,
                $"The registered operation version is {descriptor.Version}.", "/operationVersion");
        }

        if (catalog.CheckOperationTarget(plan, submission.EntityId) is { } target)
        {
            return Reject(submission, AdmissionFailure.Unprocessable, ErrorCodes.TargetInvalid, target, "/entityId");
        }

        if (plan.ValidateInput(submission.Input) is { } schema)
        {
            return Reject(submission, AdmissionFailure.Unprocessable, ErrorCodes.InputSchemaInvalid, schema, "/input");
        }

        var now = time.GetUtcNow();
        DateTimeOffset deadline;
        try
        {
            deadline = RequestDeadlines.Resolve(now, descriptor.Timeout, submission.TimeoutMs);
        }
        catch (ArgumentOutOfRangeException)
        {
            return Reject(submission, AdmissionFailure.Unprocessable, ErrorCodes.ValidationFailed,
                $"timeoutMs must be between {descriptor.Timeout.MinimumMs} and {descriptor.Timeout.MaximumMs}.", "/timeoutMs");
        }

        if (!environment.CanExecute(submission.ProviderId) ||
            !AllowsExecution(plan, environment.IsConnected(submission.ProviderId)))
        {
            return ProviderUnavailable(submission);
        }

        var offer = new NewRequest($"req-{Guid.CreateVersion7():n}", submission, fingerprint, Context(catalog, plan), now, deadline);
        Clocks.Add(offer, time);
        var result = await store.AdmitAsync(offer, options.MaximumPending, cancellationToken).ConfigureAwait(false);
        switch (result.Disposition)
        {
            case AdmissionDisposition.Accepted:
                notifications.Committed(result.Request!, result.Event!);
                dispatch.Signal();
                return new(result.Request);
            case AdmissionDisposition.Replayed:
                return new(result.Request, Replayed: true);
            case AdmissionDisposition.KeyConflict:
                return KeyConflict(submission);
            default:
                return Reject(submission, AdmissionFailure.Capacity, ErrorCodes.LimitExceeded,
                    $"{options.MaximumPending} requests are already pending. Retry later with the same key.");
        }
    }

    private RequestExecutionContext Context(CompiledCatalog catalog, OperationPlan plan) => new(
        environment.AdapterInstanceId,
        catalog.Revision,
        plan.SourceRevision,
        plan.Fingerprint,
        plan.Descriptor.InputSchema,
        plan.Descriptor.OutputSchema,
        plan.Descriptor.Cancellable,
        plan.Descriptor.SupportsProgress,
        plan.ConcurrencyKey,
        plan.ConcurrencyLimit);

    private static AdmissionOutcome KeyConflict(SubmitRequest submission) =>
        Reject(submission, AdmissionFailure.Conflict, ErrorCodes.IdempotencyKeyConflict,
            "The idempotency key identifies a submission with different content.", "/idempotencyKey");

    internal static bool AllowsExecution(OperationPlan plan, bool connected) =>
        connected || plan.Descriptor.Capabilities.Any(capability =>
            capability is SimulationCapabilities.Resume or SimulationCapabilities.Reset or
                SimulationCapabilities.Scenario or SimulationCapabilities.Statistics);

    private static AdmissionOutcome ProviderUnavailable(SubmitRequest submission) =>
        Reject(submission, AdmissionFailure.Unavailable, ErrorCodes.ProviderUnavailable, "The provider is unavailable.");

    private static AdmissionOutcome Reject(
        SubmitRequest submission, AdmissionFailure failure, string code, string detail, string? field = null) =>
        new(null, Rejection: new(failure, code, detail, field, submission.CorrelationId));
}
