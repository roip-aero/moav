using System.Collections.Immutable;
using Moav.Contracts.Requests;

namespace Moav.Application.Requests.Abstractions;

/// <summary>Atomic, idempotent admission.</summary>
public interface IRequestAdmissionStore
{
    /// <summary>
    /// Finds the request owning a key, so an existing key resolves before any new-work availability or capacity check.
    /// </summary>
    Task<StoredRequest?> FindByKeyAsync(string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>
    /// In one transaction: resolves the key (replay or conflict), then enforces <paramref name="maximumPending"/> on the
    /// number of <see cref="RequestStatus.Accepted"/> requests, then commits the key, fingerprint, context, Accepted state at
    /// revision 1, deadline and first event. Nothing is visible unless all of it committed.
    /// </summary>
    Task<AdmissionResult> AdmitAsync(NewRequest request, int maximumPending, CancellationToken cancellationToken);
}

/// <summary>Revision-checked writes. Each commit increments the revision by one and appends the matching event.</summary>
public interface IRequestTransitionStore
{
    /// <summary>Applies a state change allowed by <see cref="Domain.Requests.RequestLifecycle"/>.</summary>
    Task<TransitionResult> TransitionAsync(RequestTransition transition, CancellationToken cancellationToken);

    /// <summary>Stores the latest progress of a request that accepts progress.</summary>
    Task<TransitionResult> RecordProgressAsync(RequestProgressUpdate update, CancellationToken cancellationToken);

    /// <summary>Records late evidence separately from the immutable request.</summary>
    Task RecordLateEvidenceAsync(LateEvidence evidence, CancellationToken cancellationToken);
}

/// <summary>Authoritative reads.</summary>
public interface IRequestQueries
{
    /// <summary>Returns the request, or null when unknown or purged.</summary>
    Task<StoredRequest?> GetAsync(string requestId, CancellationToken cancellationToken);

    /// <summary>Returns one filtered page.</summary>
    Task<RequestLedgerPage<StoredRequest>> QueryAsync(RequestQuery query, CancellationToken cancellationToken);

    /// <summary>Returns events in revision order, or null when the request is unknown.</summary>
    Task<RequestLedgerPage<RequestEvent>?> ReadEventsAsync(string requestId, int limit, string? cursor, CancellationToken cancellationToken);
}

/// <summary>Reads unresolved work for dispatch and restart recovery.</summary>
public interface IRequestRecovery
{
    /// <summary>
    /// Returns nonterminal requests with a sequence greater than <paramref name="afterSequence"/>, in acceptance order.
    /// </summary>
    Task<ImmutableArray<StoredRequest>> ReadUnresolvedAsync(long afterSequence, int limit, CancellationToken cancellationToken);
}

/// <summary>Retention of terminal requests, independent of observation retention.</summary>
public interface IRequestRetention
{
    /// <summary>
    /// Atomically removes up to <paramref name="maximum"/> terminal requests completed before
    /// <paramref name="completedBefore"/> with their keys, events and evidence. Unresolved work is never removed. The caller
    /// keeps the cutoff at least 24 hours in the past, which also keeps every key for at least 24 hours. Returns the number
    /// of requests removed.
    /// </summary>
    Task<int> PurgeAsync(DateTimeOffset completedBefore, int maximum, CancellationToken cancellationToken);
}

/// <summary>The durable request ledger, independent of observation history.</summary>
public interface IRequestLedger : IRequestAdmissionStore, IRequestTransitionStore, IRequestQueries, IRequestRecovery, IRequestRetention;

/// <summary>Receives committed revisions, after their write succeeded.</summary>
public interface IRequestNotifications
{
    /// <summary>Offers a committed revision. Never blocks and never throws; slow consumers reconcile through queries.</summary>
    void Committed(StoredRequest request, RequestEvent committed);
}
