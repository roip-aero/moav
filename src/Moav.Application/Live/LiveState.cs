using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using Moav.Application.Catalog;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;
using Moav.Domain.State;

[assembly: InternalsVisibleTo("Moav.Provider.Conformance.Tests")]

namespace Moav.Application.Live;

/// <summary>Outcome of a subscribe request.</summary>
/// <param name="Accepted">False when the request was rejected atomically; nothing was registered.</param>
/// <param name="Subscription">The registered subscription when accepted.</param>
/// <param name="Snapshot">Current state of every subscribed stream captured at <paramref name="BoundarySequence"/> (empty when not requested).</param>
/// <param name="BoundarySequence">Last ingestion sequence included in the snapshot. Queued observations are strictly after it.</param>
/// <param name="Rejections">Per-stream reasons when rejected.</param>
/// <param name="RejectionCode">Request-level reason when rejected. For per-stream rejections it is the code they share, or VALIDATION_FAILED when they differ.</param>
public sealed record SubscribeOutcome(
    bool Accepted,
    LiveSubscription? Subscription,
    IReadOnlyList<CurrentSignalState> Snapshot,
    long BoundarySequence,
    IReadOnlyList<StreamRejection> Rejections,
    string? RejectionCode)
{
    /// <summary>Unreported overflow plus pending items discarded with the replaced revision.</summary>
    public long Discarded { get; init; }
}

public sealed record ReportSubscribeOutcome(bool Accepted, LiveReportSubscription? Subscription,
    IReadOnlyList<CurrentReportState> Snapshot, long BoundarySequence,
    IReadOnlyList<ReportStreamRejection> Rejections, string? RejectionCode)
{
    /// <summary>Unreported overflow plus pending items discarded with the replaced revision.</summary>
    public long Discarded { get; init; }
}

/// <summary>Result of committing one admitted report.</summary>
/// <param name="Report">The report occurrence with final flags (out of order when older than the current report state).</param>
/// <param name="Signals">The extracted signal observations with final flags.</param>
public sealed record CommittedReport(ReportObservation Report, IReadOnlyList<SignalObservation> Signals);

/// <summary>
/// Current state of every signal stream and report plus live subscription routing, guarded by one gate. Committing a report's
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
    private readonly Dictionary<string, SyntheticSession> sessions = new(StringComparer.Ordinal);
    private sealed record SyntheticSession(string Id, long Generation, long FirstSequence);
    private readonly Dictionary<(string ProviderId, string? EntityId, string ReportId), ReportObservation> reports = [];
    private readonly Dictionary<(string ProviderId, string? EntityId, string ReportId), ReportObservation> arrivals = [];
    private readonly Dictionary<(string ConnectionId, string SubscriptionId), SubscriptionRegistration> subscriptions = [];
    private readonly Dictionary<StreamKey, List<LiveSubscription>> interest = [];
    private readonly Dictionary<ReportKey, List<LiveReportSubscription>> reportInterest = [];
    private long committedSequence;

    /// <summary>Creates the store.</summary>
    public LiveState(CompiledCatalog catalog, TimeProvider time, IngestionOptions options)
    {
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>Test hook invoked inside the gate while a subscription snapshot is being captured.</summary>
    internal Action? CaptureHookForTests { get; set; }

    /// <summary>Test hook invoked by <see cref="Commit"/> immediately before it waits for the gate.</summary>
    internal Action? CommitHookForTests { get; set; }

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
                return interest.Count + reportInterest.Count;
            }
        }
    }

    /// <summary>
    /// Commits one admitted report and its extracted observations at the report's ingestion sequence, atomically:
    /// flags late observations, applies eligible ones to signal and report state and routes them to interested
    /// subscriptions according to their delivery mode. Returns the report and observations with final flags.
    /// </summary>
    /// <remarks>
    /// <see cref="DeliveryMode.Latest"/> receives only observations that changed current state. Other modes receive every
    /// eligible occurrence (including duplicates and late arrivals) subject to the quality policy; <see cref="DeliveryMode.OnChange"/>
    /// then suppresses unchanged ones in the subscription queue.
    /// </remarks>
    public CommittedReport Commit(ReportObservation report, IReadOnlyList<SignalObservation> observations,
        long? syntheticSessionGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(observations);
        var ingestionSequence = report.IngestionSequence;
        var result = new List<SignalObservation>(observations.Count);
        CommitHookForTests?.Invoke();
        lock (gate)
        {
            if (ingestionSequence <= committedSequence)
            {
                throw new InvalidOperationException($"Ingestion sequence {ingestionSequence} is not after committed sequence {committedSequence}.");
            }

            // A trusted start advances the fence even if its measurement is a duplicate. Earlier state stays visible
            // until each stream receives its first eligible replacement in the new generation.
            var session = sessions.GetValueOrDefault(report.ProviderId);
            if (syntheticSessionGeneration is { } generation &&
                !string.IsNullOrEmpty(report.SourceSessionId) &&
                (session is null || (generation > session.Generation && report.SourceSessionId != session.Id)))
            {
                session = new SyntheticSession(report.SourceSessionId, generation, ingestionSequence);
                sessions[report.ProviderId] = session;
            }

            var fenced = session is not null && (session.Id != report.SourceSessionId ||
                (syntheticSessionGeneration is { } start && start < session.Generation));
            var firstSequence = session?.FirstSequence ?? 0;
            var finalReport = ApplyReport(report, fenced, firstSequence);
            arrivals[(report.ProviderId, report.EntityId, report.ReportId)] = finalReport;
            var reportKey = new ReportKey(report.ProviderId, report.EntityId, report.ReportId);
            if (reportInterest.TryGetValue(reportKey, out var listeners))
            {
                var current = (finalReport.Flags & (ObservationFlags.Duplicate | ObservationFlags.OutOfOrder)) == 0;
                foreach (var listener in listeners)
                {
                    if ((current || listener.Delivery.Delivery != DeliveryMode.Latest) &&
                        Wants(listener.Delivery.QualityPolicy, finalReport.Flags, finalReport.Validity, Availability.Present))
                    {
                        listener.Queue.Enqueue(reportKey, finalReport);
                    }
                }
            }

            foreach (var observation in observations)
            {
                var key = new StreamKey(observation.ProviderId, observation.EntityId, observation.SignalId);
                if (!cells.TryGetValue(key, out var cell))
                {
                    cell = new SignalStateCell();
                    cells.Add(key, cell);
                }

                // Ordering is judged independently of duplication: a late duplicate carries both flags.
                var final = observation;
                if (fenced || cell.IsOutOfOrder(observation, firstSequence))
                {
                    final = observation with { Flags = observation.Flags | ObservationFlags.OutOfOrder };
                }

                var applied = cell.Offer(final, firstSequence) == StateUpdate.Applied;
                result.Add(final);

                if (interest.TryGetValue(key, out var subscribers))
                {
                    foreach (var subscription in subscribers)
                    {
                        if ((applied || subscription.Delivery.Delivery != DeliveryMode.Latest) && Wants(subscription.Delivery.QualityPolicy, final.Flags, final.Validity, final.Availability))
                        {
                            subscription.Queue.Enqueue(key, final);
                        }
                    }
                }
            }

            committedSequence = ingestionSequence;
            return new CommittedReport(finalReport, result);
        }
    }

    // Only called on the private, unpublished instance owned by the restoration reader.
    internal void ResetSessionFences() => sessions.Clear();

    internal void CompleteRestoration()
    {
        foreach (var cell in cells.Values)
        {
            cell.CompleteRestoration();
        }
        foreach (var key in reports.Keys)
        {
            reports[key] = reports[key] with { IngestionSequence = 0 };
        }
        foreach (var key in arrivals.Keys)
        {
            arrivals[key] = arrivals[key] with { IngestionSequence = 0 };
        }
        sessions.Clear();
        committedSequence = 0;
    }

    /// <summary>
    /// Checks that <paramref name="stream"/> names a declared report stream: a known report of the origin and, for
    /// entity-scoped reports, a declared entity of that origin (or no entity for source-level reports).
    /// Returns null when valid, otherwise an error code and detail.
    /// </summary>
    public (string Code, string Detail)? CheckReportStream(ReportKey stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!new StreamKey(stream.ProviderId, stream.EntityId, stream.ReportId).IsValid)
        {
            return (ErrorCodes.InvalidIdentifier, "Malformed report stream identifier.");
        }

        if (!catalog.TryGetReport(stream.ProviderId, stream.ReportId, out var plan))
        {
            return (ErrorCodes.UnknownStream, "Report is not declared by this provider.");
        }

        if (plan.Descriptor.EntityScoped && stream.EntityId is null)
        {
            return (ErrorCodes.AmbiguousTarget, "An entity is required.");
        }

        if (stream.EntityId is not null && (!plan.Descriptor.EntityScoped || !catalog.HasEntity(stream.ProviderId, stream.EntityId)))
        {
            return (ErrorCodes.UnknownStream, "Entity is not valid for this report.");
        }

        return null;
    }

    /// <summary>
    /// Latest eligible occurrence of explicit report streams, captured atomically. Streams must already be validated
    /// with <see cref="CheckReportStream"/>. A stream without state has no <see cref="CurrentReportState.Latest"/>.
    /// </summary>
    public IReadOnlyList<CurrentReportState> QueryReports(IReadOnlyList<ReportKey> streams)
    {
        ArgumentNullException.ThrowIfNull(streams);
        lock (gate)
        {
            return [.. streams.Select(key => new CurrentReportState(key.ProviderId, key.EntityId, key.ReportId,
                reports.GetValueOrDefault((key.ProviderId, key.EntityId, key.ReportId))))];
        }
    }

    /// <summary>Latest eligible occurrence of a report of an origin and entity, or null if none was admitted.</summary>
    public ReportObservation? QueryReport(string providerId, string? entityId, string reportId)
    {
        lock (gate)
        {
            return reports.GetValueOrDefault((providerId, entityId, reportId));
        }
    }

    /// <summary>Most recent accepted report, including late and duplicate arrivals.</summary>
    public ReportObservation? QueryReportArrival(string providerId, string? entityId, string reportId)
    {
        lock (gate)
        {
            return arrivals.GetValueOrDefault((providerId, entityId, reportId));
        }
    }

    /// <summary>Latest arrival and the independent receipt used to evaluate measurement freshness.</summary>
    public (SignalObservation? LastArrival, DateTimeOffset? LastMeasurementReceived) QueryDiagnostics(StreamKey stream)
    {
        lock (gate)
        {
            var cell = cells.GetValueOrDefault(stream);
            return (cell?.LastArrival, cell?.LastMeasurementReceived);
        }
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
    public SubscribeOutcome Subscribe(string connectionId, SubscribeSignalsRequest request) =>
        Register(connectionId, request, replace: false);

    public SubscribeOutcome UpdateSignalSubscription(string connectionId, UpdateSignalSubscriptionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Register(connectionId, new SubscribeSignalsRequest(request.SubscriptionId, request.Streams, request.Delivery,
            request.IntervalMs, request.QualityPolicy, request.IncludeSnapshot), replace: true);
    }

    private SubscribeOutcome Register(string connectionId, SubscribeSignalsRequest request, bool replace)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.SubscriptionId) || request.SubscriptionId.Length > 256)
        {
            return Rejected(ErrorCodes.ValidationFailed);
        }

        if (request.Streams.Count == 0 || request.Streams.Contains(null!) || !Enum.IsDefined(request.Delivery) || !Enum.IsDefined(request.QualityPolicy))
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
            var codes = rejections.Select(r => r.Code).Distinct(StringComparer.Ordinal).ToList();
            return new SubscribeOutcome(false, null, [], 0, rejections, codes.Count == 1 ? codes[0] : ErrorCodes.ValidationFailed);
        }

        var delivery = new EffectiveDelivery(
            request.Delivery,
            request.Delivery == DeliveryMode.Latest ? Math.Clamp(request.IntervalMs ?? 100, 10, 60_000) : null,
            request.QualityPolicy,
            request.IncludeSnapshot);

        lock (gate)
        {
            var id = (connectionId, request.SubscriptionId);
            var previous = subscriptions.GetValueOrDefault(id);
            if (replace && previous is not LiveSubscription)
            {
                return Rejected(ErrorCodes.NotFound);
            }
            if (!replace && previous is not null)
            {
                return Rejected(ErrorCodes.DuplicateSubscription);
            }

            var old = (LiveSubscription?)previous;
            var subscription = new LiveSubscription(connectionId, request.SubscriptionId, distinct.ToFrozenSet(),
                delivery, checked((old?.Revision ?? 0) + 1), options.SubscriptionQueueCapacity, time);
            if (old is not null)
            {
                subscription.Queue.InheritBaseline(old.Queue, subscription.Streams);
            }
            var added = distinct.Where(key => old is null || !old.Streams.Contains(key));
            List<CurrentSignalState> snapshot = [];
            if (request.IncludeSnapshot)
            {
                CaptureHookForTests?.Invoke();
                snapshot = Capture(added);
                subscription.Queue.SeedBaseline(snapshot.Where(s => s.Latest is not null).Select(s => (new StreamKey(s.ProviderId, s.EntityId, s.SignalId), s.Latest!)));
            }

            var discarded = Install(id, old, subscription, interest, subscription.Streams);
            return new SubscribeOutcome(true, subscription, snapshot, committedSequence, [], null) { Discarded = discarded };
        }
    }

    public ReportSubscribeOutcome SubscribeReports(string connectionId, SubscribeReportsRequest request) =>
        Register(connectionId, request, replace: false);

    public ReportSubscribeOutcome UpdateReportSubscription(string connectionId, UpdateReportSubscriptionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Register(connectionId, new SubscribeReportsRequest(request.SubscriptionId, request.Streams, request.Delivery,
            request.IntervalMs, request.QualityPolicy, request.IncludeSnapshot), replace: true);
    }

    private ReportSubscribeOutcome Register(string connectionId, SubscribeReportsRequest request, bool replace)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        ArgumentNullException.ThrowIfNull(request);
        var distinct = request.Streams.Distinct().ToList();
        var rejections = new List<ReportStreamRejection>();
        ReportSubscribeOutcome Reject(string code) => new(false, null, [], 0, rejections, code);

        if (string.IsNullOrWhiteSpace(request.SubscriptionId) || request.SubscriptionId.Length > 256 ||
            distinct.Count == 0 || distinct.Contains(null!) || !Enum.IsDefined(request.Delivery) || !Enum.IsDefined(request.QualityPolicy))
        {
            return Reject(ErrorCodes.ValidationFailed);
        }

        if (distinct.Count > options.MaxReportStreamsPerSubscription)
        {
            return Reject(ErrorCodes.LimitExceeded);
        }

        foreach (var key in distinct)
        {
            if (CheckReportStream(key) is { } problem)
            {
                rejections.Add(new(key, problem.Code, problem.Detail));
            }
        }

        if (rejections.Count > 0)
        {
            var code = rejections[0].Code;
            return Reject(rejections.All(r => r.Code == code) ? code : ErrorCodes.ValidationFailed);
        }

        var delivery = new EffectiveDelivery(request.Delivery,
            request.Delivery == DeliveryMode.Latest ? Math.Clamp(request.IntervalMs ?? 100, 10, 60_000) : null,
            request.QualityPolicy, request.IncludeSnapshot);
        lock (gate)
        {
            var id = (connectionId, request.SubscriptionId);
            var previous = subscriptions.GetValueOrDefault(id);
            if (replace && previous is not LiveReportSubscription)
            {
                return Reject(ErrorCodes.NotFound);
            }
            if (!replace && previous is not null)
            {
                return Reject(ErrorCodes.DuplicateSubscription);
            }

            var old = (LiveReportSubscription?)previous;
            var subscription = new LiveReportSubscription(connectionId, request.SubscriptionId, distinct.ToFrozenSet(),
                delivery, checked((old?.Revision ?? 0) + 1), options.SubscriptionQueueCapacity, time);
            if (old is not null)
            {
                subscription.Queue.InheritBaseline(old.Queue, subscription.Streams);
            }
            var added = distinct.Where(key => old is null || !old.Streams.Contains(key));
            List<CurrentReportState> snapshot = [];
            if (request.IncludeSnapshot)
            {
                CaptureHookForTests?.Invoke();
                foreach (var key in added)
                {
                    var latest = reports.GetValueOrDefault((key.ProviderId, key.EntityId, key.ReportId));
                    snapshot.Add(new(key.ProviderId, key.EntityId, key.ReportId, latest));
                    if (latest is not null)
                    {
                        subscription.Queue.SeedBaseline([(key, latest)]);
                    }
                }
            }

            var discarded = Install(id, old, subscription, reportInterest, subscription.Streams);
            return new(true, subscription, snapshot, committedSequence, [], null) { Discarded = discarded };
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

    /// <summary>
    /// Releases <paramref name="subscription"/> only if it is still the registered instance for its connection and ID, so a
    /// stale holder can never release a replacement that reuses the ID. Returns false otherwise.
    /// </summary>
    public bool Unsubscribe(SubscriptionRegistration subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        lock (gate)
        {
            var key = (subscription.ConnectionId, subscription.SubscriptionId);
            if (!subscriptions.TryGetValue(key, out var registered) || !ReferenceEquals(registered, subscription))
            {
                return false;
            }

            subscriptions.Remove(key);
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

    private static bool Wants(QualityPolicy policy, ObservationFlags flags, Validity validity, Availability availability) => policy switch
    {
        QualityPolicy.ExcludeDuplicates => !flags.HasFlag(ObservationFlags.Duplicate),
        QualityPolicy.ValidMeasurements => !flags.HasFlag(ObservationFlags.Duplicate) &&
            !flags.HasFlag(ObservationFlags.OutOfOrder) &&
            availability == Availability.Present && validity == Validity.Valid,
        _ => true,
    };

    private static SubscribeOutcome Rejected(string code) => new(false, null, [], 0, [], code);

    private static int CompareOrder(ReportObservation a, ReportObservation b)
    {
        var byTime = (a.SourceTimestamp ?? a.ReceivedTimestamp).CompareTo(b.SourceTimestamp ?? b.ReceivedTimestamp);
        return byTime != 0 ? byTime : a.IngestionSequence.CompareTo(b.IngestionSequence);
    }

    /// <summary>
    /// Updates report state with the latest eligible occurrence. Duplicates never replace it; a late occurrence is
    /// flagged out of order and kept out of current state.
    /// </summary>
    private ReportObservation ApplyReport(ReportObservation report, bool fenced, long firstSequence)
    {
        // Ordering flags first, independently of duplication; only then are duplicates and late reports kept out of state.
        var key = (report.ProviderId, report.EntityId, report.ReportId);
        if (fenced || (reports.TryGetValue(key, out var current) && current.IngestionSequence >= firstSequence && CompareOrder(report, current) < 0))
        {
            return report with { Flags = report.Flags | ObservationFlags.OutOfOrder };
        }

        if ((report.Flags & (ObservationFlags.Duplicate | ObservationFlags.OutOfOrder)) == 0)
        {
            reports[key] = report;
        }

        return report;
    }

    // The commit gate covers capture, retirement and publication. A dispatcher holding the old
    // instance can only drain its own revision and cannot unregister the new one.
    private long Install<TKey, T>((string, string) id, T? old, T subscription,
        Dictionary<TKey, List<T>> index, IEnumerable<TKey> streams) where TKey : notnull where T : SubscriptionRegistration
    {
        var discarded = old?.Seal().Total ?? 0;
        if (old is not null)
        {
            Release(old);
        }
        subscriptions[id] = subscription;
        foreach (var key in streams)
        {
            if (!index.TryGetValue(key, out var list))
            {
                list = [];
                index.Add(key, list);
            }
            list.Add(subscription);
        }
        return discarded;
    }

    private void Release(SubscriptionRegistration subscription)
    {
        if (subscription is LiveSubscription signal)
        {
            RemoveInterest(interest, signal.Streams, signal);
        }
        else if (subscription is LiveReportSubscription report)
        {
            RemoveInterest(reportInterest, report.Streams, report);
        }
        subscription.Close();
    }

    private static void RemoveInterest<TKey, T>(Dictionary<TKey, List<T>> index, IEnumerable<TKey> streams, T subscription) where TKey : notnull
    {
        foreach (var key in streams)
        {
            var list = index[key];
            list.Remove(subscription);
            if (list.Count == 0)
            {
                index.Remove(key);
            }
        }
    }

    private List<CurrentSignalState> Capture(IEnumerable<StreamKey> streams)
    {
        var now = time.GetUtcNow();
        var states = new List<CurrentSignalState>();
        foreach (var stream in streams)
        {
            cells.TryGetValue(stream, out var cell);
            var staleAfter = catalog.TryGetSignal(stream.ProviderId, stream.Id, out var plan) ? plan.Descriptor.StaleAfterMs : null;
            var freshness = FreshnessPolicy.Evaluate(cell?.LastMeasurementReceived, staleAfter, now);
            states.Add(new CurrentSignalState(stream.ProviderId, stream.EntityId, stream.Id, cell?.Latest, cell?.LastValid, freshness, now));
        }

        return states;
    }
}
