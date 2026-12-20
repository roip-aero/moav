using Moav.Application.Catalog;
using Moav.Contracts.Errors;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;
using Moav.Domain.State;

namespace Moav.Application.Live;

/// <summary>Outcome of a subscribe request.</summary>
/// <param name="Accepted">False when the request was rejected atomically; nothing was registered.</param>
/// <param name="Subscription">The registered subscription when accepted.</param>
/// <param name="Snapshot">Current state of every subscribed stream captured at <paramref name="BoundarySequence"/> (empty when not requested).</param>
/// <param name="BoundarySequence">Last ingestion sequence included in the snapshot. Queued observations are strictly after it.</param>
/// <param name="Rejections">Per-stream reasons when rejected.</param>
/// <param name="RejectionCode">Request-level reason when rejected for a reason other than individual streams.</param>
public sealed record SubscribeOutcome(
    bool Accepted,
    LiveSubscription? Subscription,
    IReadOnlyList<CurrentSignalState> Snapshot,
    long BoundarySequence,
    IReadOnlyList<StreamRejection> Rejections,
    string? RejectionCode);

/// <summary>
/// Current state of every signal stream plus live subscription routing, guarded by one gate. Committing a report's
/// observations and capturing a subscription snapshot are mutually atomic, which yields an exact snapshot boundary:
/// each observation is either in a subscriber's snapshot or in its queue, never both and never neither.
/// </summary>
public sealed class LiveState
{
    private readonly object gate = new();
    private readonly CompiledCatalog catalog;
    private readonly TimeProvider time;
    private readonly IngestionOptions options;
    private readonly Dictionary<StreamKey, SignalStateCell> cells = [];
    private readonly Dictionary<(string ConnectionId, string SubscriptionId), LiveSubscription> subscriptions = [];
    private readonly Dictionary<StreamKey, List<LiveSubscription>> interest = [];
    private long committedSequence;

    /// <summary>Creates the store.</summary>
    public LiveState(CompiledCatalog catalog, TimeProvider time, IngestionOptions options)
    {
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>Highest ingestion sequence whose observations are committed to current state.</summary>
    public long CommittedSequence
    {
        get
        {
            lock (gate)
            {
                return committedSequence;
            }
        }
    }

    /// <summary>Number of registered subscriptions.</summary>
    public int SubscriptionCount
    {
        get
        {
            lock (gate)
            {
                return subscriptions.Count;
            }
        }
    }

    /// <summary>Number of streams with at least one interested subscription.</summary>
    public int InterestedStreamCount
    {
        get
        {
            lock (gate)
            {
                return interest.Count;
            }
        }
    }

    /// <summary>
    /// Commits the extracted observations of one admitted report at <paramref name="ingestionSequence"/>: flags late
    /// observations, applies eligible ones to current state and routes all of them to interested subscriptions.
    /// Returns the observations with final flags.
    /// </summary>
    public IReadOnlyList<SignalObservation> Commit(long ingestionSequence, IReadOnlyList<SignalObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        var result = new List<SignalObservation>(observations.Count);
        lock (gate)
        {
            if (ingestionSequence <= committedSequence)
            {
                throw new InvalidOperationException($"Ingestion sequence {ingestionSequence} is not after committed sequence {committedSequence}.");
            }

            foreach (var observation in observations)
            {
                var key = new StreamKey(observation.ProviderId, observation.EntityId, observation.SignalId);
                if (!cells.TryGetValue(key, out var cell))
                {
                    cell = new SignalStateCell();
                    cells.Add(key, cell);
                }

                var final = observation;
                if (!observation.Flags.HasFlag(ObservationFlags.Duplicate) && cell.IsOutOfOrder(observation))
                {
                    final = observation with { Flags = observation.Flags | ObservationFlags.OutOfOrder };
                }

                cell.Offer(final);
                result.Add(final);

                if (interest.TryGetValue(key, out var subscribers))
                {
                    foreach (var subscription in subscribers)
                    {
                        if (Wants(subscription.Delivery.QualityPolicy, final))
                        {
                            subscription.Queue.Enqueue(key, final);
                        }
                    }
                }
            }

            committedSequence = ingestionSequence;
        }

        return result;
    }

    /// <summary>Current state of explicit streams. Streams must already be validated against the catalog.</summary>
    public IReadOnlyList<CurrentSignalState> Query(IReadOnlyList<StreamKey> streams)
    {
        ArgumentNullException.ThrowIfNull(streams);
        lock (gate)
        {
            return Capture(streams);
        }
    }

    /// <summary>
    /// Validates and registers a subscription for <paramref name="connectionId"/>. Invalid selections are rejected
    /// atomically with per-stream reasons. On success the snapshot and the queue boundary are captured together.
    /// </summary>
    public SubscribeOutcome Subscribe(string connectionId, SubscribeSignalsRequest request)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.SubscriptionId) || request.SubscriptionId.Length > 256)
        {
            return Rejected(ErrorCodes.ValidationFailed);
        }

        if (request.Streams.Count == 0)
        {
            return Rejected(ErrorCodes.ValidationFailed);
        }

        var distinct = request.Streams.Distinct().ToList();
        if (distinct.Count > options.MaxSignalStreamsPerSubscription)
        {
            return Rejected(ErrorCodes.LimitExceeded);
        }

        var rejections = new List<StreamRejection>();
        foreach (var stream in distinct)
        {
            if (catalog.CheckSignalStream(stream) is { } problem)
            {
                rejections.Add(new StreamRejection(stream, problem.Code, problem.Detail));
            }
        }

        if (rejections.Count > 0)
        {
            return new SubscribeOutcome(false, null, [], 0, rejections, ErrorCodes.UnknownStream);
        }

        var delivery = new EffectiveDelivery(
            request.Delivery,
            request.Delivery == DeliveryMode.Latest ? Math.Clamp(request.IntervalMs ?? 100, 10, 60_000) : null,
            request.QualityPolicy,
            request.IncludeSnapshot);

        lock (gate)
        {
            if (subscriptions.ContainsKey((connectionId, request.SubscriptionId)))
            {
                return Rejected(ErrorCodes.DuplicateSubscription);
            }

            var subscription = new LiveSubscription(connectionId, request.SubscriptionId, distinct.ToHashSet(), delivery, revision: 1, options.SubscriptionQueueCapacity);
            subscriptions.Add((connectionId, request.SubscriptionId), subscription);
            foreach (var stream in distinct)
            {
                if (!interest.TryGetValue(stream, out var list))
                {
                    list = [];
                    interest.Add(stream, list);
                }

                list.Add(subscription);
            }

            var snapshot = request.IncludeSnapshot ? Capture(distinct) : [];
            return new SubscribeOutcome(true, subscription, snapshot, committedSequence, [], null);
        }
    }

    /// <summary>Releases one subscription. Returns false if it was not registered.</summary>
    public bool Unsubscribe(string connectionId, string subscriptionId)
    {
        lock (gate)
        {
            if (!subscriptions.Remove((connectionId, subscriptionId), out var subscription))
            {
                return false;
            }

            Release(subscription);
            return true;
        }
    }

    /// <summary>Releases every subscription of a connection. Returns the number released.</summary>
    public int RemoveConnection(string connectionId)
    {
        lock (gate)
        {
            var owned = subscriptions.Where(p => p.Key.ConnectionId == connectionId).ToList();
            foreach (var (key, subscription) in owned)
            {
                subscriptions.Remove(key);
                Release(subscription);
            }

            return owned.Count;
        }
    }

    private static bool Wants(QualityPolicy policy, SignalObservation observation) => policy switch
    {
        QualityPolicy.ExcludeDuplicates => !observation.Flags.HasFlag(ObservationFlags.Duplicate),
        QualityPolicy.ValidMeasurements => !observation.Flags.HasFlag(ObservationFlags.Duplicate) &&
            !observation.Flags.HasFlag(ObservationFlags.OutOfOrder) &&
            observation.Availability == Availability.Present && observation.Validity == Validity.Valid,
        _ => true,
    };

    private static SubscribeOutcome Rejected(string code) => new(false, null, [], 0, [], code);

    private void Release(LiveSubscription subscription)
    {
        foreach (var stream in subscription.Streams)
        {
            if (interest.TryGetValue(stream, out var list))
            {
                list.Remove(subscription);
                if (list.Count == 0)
                {
                    interest.Remove(stream);
                }
            }
        }

        subscription.Close();
    }

    private List<CurrentSignalState> Capture(IEnumerable<StreamKey> streams)
    {
        var now = time.GetUtcNow();
        var states = new List<CurrentSignalState>();
        foreach (var stream in streams)
        {
            cells.TryGetValue(stream, out var cell);
            var staleAfter = catalog.TryGetSignal(stream.ProviderId, stream.Id, out var plan) ? plan.Descriptor.StaleAfterMs : null;
            var freshness = FreshnessPolicy.Evaluate(cell?.Latest?.ReceivedTimestamp, staleAfter, now);
            states.Add(new CurrentSignalState(stream.ProviderId, stream.EntityId, stream.Id, cell?.Latest, cell?.LastValid, freshness, now));
        }

        return states;
    }
}
