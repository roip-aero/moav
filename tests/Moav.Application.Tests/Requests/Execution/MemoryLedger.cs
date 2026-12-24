using System.Collections.Immutable;
using Moav.Application.Requests.Abstractions;
using Moav.Contracts.Requests;
using Moav.Domain.Requests;

namespace Moav.Application.Tests.Requests.Execution;

/// <summary>In-memory ledger double with revision checks, injected write failures and write barriers.</summary>
internal sealed class MemoryLedger : IRequestLedger, IRequestNotifications
{
    private readonly Lock sync = new();
    private readonly SortedDictionary<long, StoredRequest> requests = [];
    private readonly List<RequestEvent> events = [];
    private readonly List<RequestEvent> published = [];
    private readonly List<LateEvidence> evidence = [];
    private long sequence;

    /// <summary>Returns true to make a state write fail before it commits.</summary>
    public Func<RequestTransition, bool>? FailTransition { get; set; }

    /// <summary>Awaited before a state write is applied.</summary>
    public Func<RequestTransition, Task>? BeforeTransition { get; set; }

    public IReadOnlyList<RequestEvent> Published => Snapshot(published);

    public IReadOnlyList<LateEvidence> Evidence => Snapshot(evidence);

    public IReadOnlyList<RequestEvent> Events(string requestId) => [.. Snapshot(events).Where(e => e.RequestId == requestId)];

    public StoredRequest this[string requestId]
    {
        get
        {
            lock (sync)
            {
                return Find(requestId) ?? throw new KeyNotFoundException(requestId);
            }
        }
    }

    public void Committed(StoredRequest request, RequestEvent committed)
    {
        lock (sync)
        {
            // Publication must follow the commit.
            Assert.Contains(committed, events);
            published.Add(committed);
        }
    }

    public Task<StoredRequest?> FindByKeyAsync(string idempotencyKey, CancellationToken cancellationToken) =>
        Task.FromResult<StoredRequest?>(null);

    public Task<AdmissionResult> AdmitAsync(NewRequest request, int maximumPending, CancellationToken cancellationToken)
    {
        lock (sync)
        {
            if (requests.Values.Count(r => r.Detail.Status == RequestStatus.Accepted) >= maximumPending)
            {
                return Task.FromResult(new AdmissionResult(AdmissionDisposition.CapacityExhausted));
            }

            var submission = request.Submission;
            var detail = new RequestDetail(request.RequestId, submission.ProviderId, submission.OperationId, submission.OperationVersion,
                RequestStatus.Accepted, 1, request.AcceptedAt, request.Deadline, request.AcceptedAt, submission.Input, submission.EntityId);
            var stored = new StoredRequest(++sequence, detail, request.Context, request.Fingerprint);
            requests.Add(stored.Sequence, stored);
            var first = new RequestEvent(detail.RequestId, 1, detail.Status, request.AcceptedAt, false);
            events.Add(first);
            return Task.FromResult(new AdmissionResult(AdmissionDisposition.Accepted, stored, first));
        }
    }

    public async Task<TransitionResult> TransitionAsync(RequestTransition transition, CancellationToken cancellationToken)
    {
        if (BeforeTransition is { } barrier)
        {
            await barrier(transition);
        }

        if (FailTransition?.Invoke(transition) == true)
        {
            throw new RequestLedgerUnavailableException();
        }

        lock (sync)
        {
            if (Find(transition.RequestId) is not { } current)
            {
                return new TransitionResult(TransitionDisposition.NotFound);
            }

            if (current.Detail.Revision != transition.ExpectedRevision)
            {
                return new TransitionResult(TransitionDisposition.RevisionConflict, current);
            }

            if (!RequestLifecycle.CanTransition(current.Detail.Status, transition.Status))
            {
                return new TransitionResult(TransitionDisposition.Forbidden, current);
            }

            var outcome = RequestLifecycle.IsTerminal(transition.Status)
                ? new RequestOutcome(transition.OccurredAt, transition.EffectUncertain, transition.Result, transition.Error)
                : null;
            var detail = current.Detail with
            {
                Status = transition.Status,
                Revision = current.Detail.Revision + 1,
                UpdatedAt = transition.OccurredAt,
                Outcome = outcome,
            };
            return Commit(current, detail, new RequestEvent(detail.RequestId, detail.Revision, detail.Status, transition.OccurredAt,
                transition.Result is not null, null, transition.Error));
        }
    }

    public bool FailProgress { get; set; }

    public Task<TransitionResult> RecordProgressAsync(RequestProgressUpdate update, CancellationToken cancellationToken)
    {
        lock (sync)
        {
            if (FailProgress)
            {
                throw new RequestLedgerUnavailableException();
            }

            var current = Find(update.RequestId)!;
            if (current.Detail.Revision != update.ExpectedRevision)
            {
                return Task.FromResult(new TransitionResult(TransitionDisposition.RevisionConflict, current));
            }

            if (!RequestLifecycle.AcceptsProgress(current.Detail.Status))
            {
                return Task.FromResult(new TransitionResult(TransitionDisposition.Forbidden, current));
            }

            var detail = current.Detail with { Revision = current.Detail.Revision + 1, Progress = update.Progress, UpdatedAt = update.OccurredAt };
            return Task.FromResult(Commit(current, detail,
                new RequestEvent(detail.RequestId, detail.Revision, detail.Status, update.OccurredAt, false, update.Progress)));
        }
    }

    public bool FailEvidence { get; set; }

    public Task RecordLateEvidenceAsync(LateEvidence late, CancellationToken cancellationToken)
    {
        lock (sync)
        {
            if (FailEvidence)
            {
                throw new RequestLedgerUnavailableException();
            }

            evidence.Add(late);
        }

        return Task.CompletedTask;
    }

    public Task<StoredRequest?> GetAsync(string requestId, CancellationToken cancellationToken)
    {
        lock (sync)
        {
            return Task.FromResult(Find(requestId));
        }
    }

    public Task<ImmutableArray<StoredRequest>> ReadUnresolvedAsync(long afterSequence, int limit, CancellationToken cancellationToken)
    {
        lock (sync)
        {
            return Task.FromResult(requests.Values
                .Where(r => r.Sequence > afterSequence && !RequestLifecycle.IsTerminal(r.Detail.Status))
                .Take(limit)
                .ToImmutableArray());
        }
    }

    public Task<RequestLedgerPage<StoredRequest>> QueryAsync(RequestQuery query, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<RequestLedgerPage<RequestEvent>?> ReadEventsAsync(string requestId, int limit, string? cursor, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<int> PurgeAsync(DateTimeOffset completedBefore, int maximum, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    private StoredRequest? Find(string requestId) => requests.Values.FirstOrDefault(r => r.Detail.RequestId == requestId);

    private TransitionResult Commit(StoredRequest current, RequestDetail detail, RequestEvent committed)
    {
        var next = current with { Detail = detail };
        requests[current.Sequence] = next;
        events.Add(committed);
        return new TransitionResult(TransitionDisposition.Committed, next, committed);
    }

    private T[] Snapshot<T>(List<T> list)
    {
        lock (sync)
        {
            return [.. list];
        }
    }
}
