using Microsoft.Data.Sqlite;
using Moav.Application.Requests.Abstractions;
using Moav.Application.Requests.Admission;
using Moav.Contracts.Requests;
using Moav.Domain.Requests;

namespace Moav.Infrastructure.Sqlite.Requests;

public sealed partial class SqliteRequestLedger
{
    /// <inheritdoc />
    public Task<AdmissionResult> AdmitAsync(NewRequest request, int maximumPending,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumPending);
        return Write(transaction => Admit(transaction, request, maximumPending), cancellationToken);
    }

    /// <inheritdoc />
    public Task<TransitionResult> TransitionAsync(RequestTransition transition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transition);
        Validate(transition);
        return Write(transaction => Apply(transaction, transition), cancellationToken);
    }

    /// <inheritdoc />
    public Task<TransitionResult> RecordProgressAsync(RequestProgressUpdate update,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(update.Progress, nameof(update));
        return Write(transaction => Apply(transaction, update), cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Evidence for an unknown or purged request has nothing to belong to and is dropped.</remarks>
    public Task RecordLateEvidenceAsync(LateEvidence evidence, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return Write(
            transaction => Execute(transaction,
                """
                INSERT INTO late_evidence(sequence, observed_at, code, detail)
                SELECT sequence, $at, $code, $detail FROM requests WHERE request_id=$id
                """,
                ("$id", evidence.RequestId), ("$at", Ticks(evidence.ObservedAt)), ("$code", evidence.Code),
                ("$detail", evidence.Detail)),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> PurgeAsync(DateTimeOffset completedBefore, int maximum, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);

        // Events and evidence cascade. Requiring the acceptance time too keeps a key for the whole period even when
        // the clock stepped back between acceptance and completion.
        return Write(
            transaction => Execute(transaction,
                """
                DELETE FROM requests WHERE sequence IN (
                    SELECT sequence FROM requests
                    WHERE completed_at IS NOT NULL AND completed_at < $cutoff AND accepted_at < $cutoff
                    ORDER BY completed_at, sequence LIMIT $maximum)
                """,
                ("$cutoff", Ticks(completedBefore)), ("$maximum", maximum)),
            cancellationToken);
    }

    private static AdmissionResult Admit(SqliteTransaction transaction, NewRequest request, int maximumPending)
    {
        var submission = request.Submission;
        if (FindKey(transaction, submission.IdempotencyKey) is { } existing)
        {
            return string.Equals(existing.Fingerprint, request.Fingerprint, StringComparison.Ordinal)
                ? new(AdmissionDisposition.Replayed, existing)
                : new(AdmissionDisposition.KeyConflict);
        }

        using (var pending = Command(transaction, "SELECT COUNT(*) FROM requests WHERE status=$status",
            ("$status", (int)RequestStatus.Accepted)))
        {
            if ((long)pending.ExecuteScalar()! >= maximumPending)
            {
                return new(AdmissionDisposition.CapacityExhausted);
            }
        }

        request = RequestAdmissionService.StampAcceptance(request);
        var context = request.Context;
        Execute(transaction,
            """
            INSERT INTO requests(request_id, idempotency_key, fingerprint, provider_id, operation_id,
                operation_version, entity_id, correlation_id, application_id, client_id, input, adapter_instance_id,
                catalog_revision, source_revision, operation_fingerprint, input_schema_id, input_schema_version,
                output_schema_id, output_schema_version, cancellable, supports_progress, concurrency_key,
                concurrency_limit, status, revision, accepted_at, deadline, updated_at, effect_uncertain)
            VALUES($id, $key, $fingerprint, $provider, $operation, $version, $entity, $correlation, $application,
                $client, $input, $adapter, $catalog, $source, $operationFingerprint, $inputSchema, $inputVersion,
                $outputSchema, $outputVersion, $cancellable, $progress, $concurrencyKey, $concurrencyLimit, $status, 1,
                $accepted, $deadline, $accepted, 0)
            """,
            ("$id", request.RequestId),
            ("$key", submission.IdempotencyKey),
            ("$fingerprint", request.Fingerprint),
            ("$provider", submission.ProviderId),
            ("$operation", submission.OperationId),
            ("$version", submission.OperationVersion),
            ("$entity", submission.EntityId),
            ("$correlation", submission.CorrelationId),
            ("$application", submission.ApplicationId),
            ("$client", submission.ClientId),
            ("$input", submission.Input.GetRawText()),
            ("$adapter", context.AdapterInstanceId),
            ("$catalog", context.CatalogRevision),
            ("$source", context.SourceRevision),
            ("$operationFingerprint", context.OperationFingerprint),
            ("$inputSchema", context.InputSchema.SchemaId),
            ("$inputVersion", context.InputSchema.Version),
            ("$outputSchema", context.OutputSchema.SchemaId),
            ("$outputVersion", context.OutputSchema.Version),
            ("$cancellable", context.Cancellable),
            ("$progress", context.SupportsProgress),
            ("$concurrencyKey", context.ConcurrencyKey),
            ("$concurrencyLimit", context.ConcurrencyLimit),
            ("$status", (int)RequestStatus.Accepted),
            ("$accepted", Ticks(request.AcceptedAt)),
            ("$deadline", Ticks(request.Deadline)));

        var stored = FindById(transaction, request.RequestId)!;
        var first = new RequestEvent(request.RequestId, 1, RequestStatus.Accepted, stored.Detail.AcceptedAt, false);
        Append(transaction, stored.Sequence, first);
        return new(AdmissionDisposition.Accepted, stored, first);
    }

    private static void Validate(RequestTransition transition)
    {
        var terminal = RequestLifecycle.IsTerminal(transition.Status);
        var succeeded = transition.Status == RequestStatus.Succeeded;
        if (succeeded != transition.Result.HasValue)
        {
            throw new ArgumentException("A result belongs to success, and only to success.", nameof(transition));
        }

        if (transition.Error is not null && (succeeded || !terminal))
        {
            throw new ArgumentException("An error belongs to an unsuccessful terminal state.", nameof(transition));
        }

        if (transition.EffectUncertain && !terminal)
        {
            throw new ArgumentException("Only an outcome can have an uncertain effect.", nameof(transition));
        }
    }

    private static TransitionResult Apply(SqliteTransaction transaction, RequestTransition transition)
    {
        var current = FindById(transaction, transition.RequestId);
        if (current is null)
        {
            return new(TransitionDisposition.NotFound);
        }

        if (current.Detail.Revision != transition.ExpectedRevision)
        {
            return new(TransitionDisposition.RevisionConflict, current);
        }

        if (!RequestLifecycle.CanTransition(current.Detail.Status, transition.Status))
        {
            return new(TransitionDisposition.Forbidden, current);
        }

        var at = Ticks(transition.OccurredAt);
        Execute(transaction,
            """
            UPDATE requests SET status=$status, revision=revision+1, updated_at=$at,
                cancellation_requested_at=COALESCE($cancellation, cancellation_requested_at),
                completed_at=$completed, effect_uncertain=$uncertain, result=$result, error_code=$code,
                error_message=$message
            WHERE sequence=$sequence
            """,
            ("$sequence", current.Sequence),
            ("$status", (int)transition.Status),
            ("$at", at),
            ("$cancellation", transition.Status == RequestStatus.CancellationRequested ? at : null),
            ("$completed", RequestLifecycle.IsTerminal(transition.Status) ? at : null),
            ("$uncertain", transition.EffectUncertain),
            ("$result", transition.Result?.GetRawText()),
            ("$code", transition.Error?.Code),
            ("$message", transition.Error?.Message));

        var committed = new RequestEvent(transition.RequestId, current.Detail.Revision + 1, transition.Status,
            Time(at), transition.Result.HasValue, Error: transition.Error);
        return Commit(transaction, current.Sequence, committed);
    }

    private static TransitionResult Apply(SqliteTransaction transaction, RequestProgressUpdate update)
    {
        var current = FindById(transaction, update.RequestId);
        if (current is null)
        {
            return new(TransitionDisposition.NotFound);
        }

        if (current.Detail.Revision != update.ExpectedRevision)
        {
            return new(TransitionDisposition.RevisionConflict, current);
        }

        if (!current.Context.SupportsProgress || !RequestLifecycle.AcceptsProgress(current.Detail.Status))
        {
            return new(TransitionDisposition.Forbidden, current);
        }

        var at = Ticks(update.OccurredAt);
        Execute(transaction,
            "UPDATE requests SET revision=revision+1, updated_at=$at, progress=$progress WHERE sequence=$sequence",
            ("$sequence", current.Sequence), ("$at", at), ("$progress", Serialize(update.Progress)));

        var committed = new RequestEvent(update.RequestId, current.Detail.Revision + 1, current.Detail.Status,
            Time(at), false, update.Progress);
        return Commit(transaction, current.Sequence, committed);
    }

    private static TransitionResult Commit(SqliteTransaction transaction, long sequence, RequestEvent committed)
    {
        Append(transaction, sequence, committed);
        return new(TransitionDisposition.Committed, FindById(transaction, committed.RequestId), committed);
    }

    private static void Append(SqliteTransaction transaction, long sequence, RequestEvent committed) =>
        Execute(transaction,
            """
            INSERT INTO events(sequence, revision, status, occurred_at, has_result, progress, error_code, error_message)
            VALUES($sequence, $revision, $status, $at, $hasResult, $progress, $code, $message)
            """,
            ("$sequence", sequence),
            ("$revision", committed.Revision),
            ("$status", (int)committed.Status),
            ("$at", Ticks(committed.Timestamp)),
            ("$hasResult", committed.HasResult),
            ("$progress", Serialize(committed.Progress)),
            ("$code", committed.Error?.Code),
            ("$message", committed.Error?.Message));
}
