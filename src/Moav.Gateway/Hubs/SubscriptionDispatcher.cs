using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Application.Live;
using Moav.Application.Requests.Notifications;
using Moav.Contracts.Errors;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Composition;
using Moav.Gateway.Diagnostics;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Hubs;

internal sealed class DeliveryOptions
{
    public int MaxConnections { get; set; } = 30;
}

/// <summary>
/// Application-facing side of <see cref="CommunicationHub"/>: connection generations, per-connection limits, subscription
/// registration in <see cref="LiveState"/>, snapshot transmission and one delivery loop per subscription.
/// </summary>
/// <remarks>
/// <para>Both registries (the connection's registrations and <see cref="LiveState"/>) change only under the connection's
/// lock, and cleanup by a delivery loop releases a subscription only if it is still the registered instance, so a stale
/// loop can never remove a replacement that reuses the ID.</para>
/// <para>Every registration made here is released on unsubscribe, on disconnect, on a send failure, on a delivery gap and
/// at shutdown, so <see cref="LiveState.SubscriptionCount"/>, <see cref="LiveState.InterestedStreamCount"/> and
/// <see cref="ActiveDeliveryLoops"/> return to zero once clients are gone. <see cref="CloseAllAsync"/> closes admission for
/// good.</para>
/// </remarks>
internal sealed partial class SubscriptionDispatcher(
    GatewayRuntime runtime,
    Health.OperationalHealth health,
    IHubContext<CommunicationHub> hub,
    IOptions<IngestionOptions> ingestionOptions,
    IOptions<DeliveryOptions> deliveryOptions,
    TimeProvider time,
    GatewayMetrics metrics,
    FailureLimiter limiter,
    RequestNotificationBroker broker,
    IOptions<RequestOptions> requestOptions,
    ILogger<SubscriptionDispatcher> logger)
{
    /// <summary>Maximum observations per <see cref="SignalBatch"/> (api.md delivery limits).</summary>
    public const int MaxBatchItems = BatchPlanner.MaxItems;

    /// <summary>Maximum batching delay once an observation is eligible, in milliseconds (api.md delivery limits).</summary>
    public const int MaxBatchDelayMs = 50;

    /// <summary><see cref="DeliveryGap.Reason"/> for subscriber queue overflow.</summary>
    public const string QueueOverflowReason = "queueOverflow";

    /// <summary><see cref="DeliveryGap.Reason"/> for an observation too large to deliver even alone.</summary>
    public const string OversizedObservationReason = "oversizedObservation";

    /// <summary>Maximum states per <see cref="SnapshotChunk"/>.</summary>
    public const int MaxSnapshotChunkStates = 100;

    private readonly ConcurrentDictionary<string, ConnectionState> connections = new(StringComparer.Ordinal);
    private readonly Lock connectionAdmission = new();
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);
    private long generations;
    private int activeLoops;
    private volatile bool admissionClosed;
    private volatile bool shuttingDown;
    private readonly ConcurrentDictionary<Task, byte> initializing = new();
    private readonly ConcurrentQueue<Task> releasedAtShutdown = new();

    /// <summary>Delivery loops that have not yet finished.</summary>
    public int ActiveDeliveryLoops => Volatile.Read(ref activeLoops);

    /// <summary>Registered hub connections.</summary>
    public int ConnectionCount => connections.Count;

    /// <summary>True when another connection would exceed the ceiling.</summary>
    public bool ConnectionsExhausted => connections.Count >= deliveryOptions.Value.MaxConnections;

    /// <summary>Test hook awaited before every event sent for a subscription: (event name, subscription ID).</summary>
    internal Func<string, string, Task>? SendHookForTests { get; set; }

    /// <summary>Test hook awaited by <see cref="SubscribeAsync"/> after its preliminary checks, before it takes the connection lock.</summary>
    internal Func<Task>? AdmissionHookForTests { get; set; }

    /// <summary>
    /// Registers a connection and assigns its gateway-wide monotonic generation. <paramref name="abort"/> closes the
    /// connection; during shutdown it is called at once and the connection is not registered. Returns null, leaving the
    /// connection unregistered and open, when the connection ceiling is reached: the caller refuses it with an error.
    /// </summary>
    public long? Connect(string connectionId, Action abort)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        ArgumentNullException.ThrowIfNull(abort);
        var generation = Interlocked.Increment(ref generations);
        lock (connectionAdmission)
        {
            if (!shuttingDown)
            {
                if (ConnectionsExhausted || !connections.TryAdd(connectionId, new ConnectionState(connectionId, generation, abort)))
                {
                    return null;
                }

                metrics.ConnectionOpened();
                return generation;
            }
        }

        abort();
        return generation;
    }

    /// <summary>
    /// Called when the application starts stopping: closes admission for good, stops every delivery loop and aborts
    /// every hub connection, including any that connects later. Clients with automatic reconnect would otherwise
    /// reconnect at once and hold the server open until the host's shutdown deadline.
    /// </summary>
    public void BeginShutdown()
    {
        lock (connectionAdmission)
        {
            shuttingDown = true;
        }
        admissionClosed = true;
        foreach (var (_, connection) in connections)
        {
            foreach (var loop in Release(connection, closeConnection: false))
            {
                releasedAtShutdown.Enqueue(loop);
            }

            try
            {
                connection.Abort();
            }
            catch (ObjectDisposedException)
            {
                // Already gone.
            }
        }
    }

    public Task<SubscriptionAck> SubscribeAsync(string connectionId, SubscribeSignalsRequest? request, IClientProxy caller, CancellationToken cancellationToken) =>
        RegisterAsync(connectionId, request?.SubscriptionId, request?.Streams, false, false, caller,
            (live, generation) => Signals(live.Subscribe(connectionId, request!), generation, request!.SubscriptionId), cancellationToken);

    public Task<SubscriptionAck> UpdateSignalsAsync(string connectionId, UpdateSignalSubscriptionRequest? request, IClientProxy caller, CancellationToken cancellationToken) =>
        RegisterAsync(connectionId, request?.SubscriptionId, request?.Streams, false, true, caller,
            (live, generation) => Signals(live.UpdateSignalSubscription(connectionId, request!), generation, request!.SubscriptionId), cancellationToken);

    public Task<ReportSubscriptionAck> SubscribeReportsAsync(string connectionId, SubscribeReportsRequest? request, IClientProxy caller, CancellationToken cancellationToken) =>
        RegisterAsync(connectionId, request?.SubscriptionId, request?.Streams, true, false, caller,
            (live, generation) => Reports(live.SubscribeReports(connectionId, request!), generation, request!.SubscriptionId), cancellationToken);

    public Task<ReportSubscriptionAck> UpdateReportsAsync(string connectionId, UpdateReportSubscriptionRequest? request, IClientProxy caller, CancellationToken cancellationToken) =>
        RegisterAsync(connectionId, request?.SubscriptionId, request?.Streams, true, true, caller,
            (live, generation) => Reports(live.UpdateReportSubscription(connectionId, request!), generation, request!.SubscriptionId), cancellationToken);

    private sealed record Admission<TAck>(SubscriptionRegistration? Subscription, TAck Ack, string? Error,
        long Boundary, IEnumerable<object> Chunks, long Discarded);

    private Admission<SubscriptionAck> Signals(SubscribeOutcome result, long generation, string id)
    {
        var sub = result.Subscription;
        var ack = new SubscriptionAck(runtime.GatewaySessionId, generation, id, sub?.Revision ?? 0, result.Accepted, sub?.Delivery, result.Rejections);
        return new(sub, ack, result.Rejections.Count == 0 ? result.RejectionCode : null, result.BoundarySequence,
            result.Snapshot.Chunk(MaxSnapshotChunkStates).DefaultIfEmpty([]).Select(states =>
                new SnapshotChunk(ack.GatewaySessionId, generation, id, ack.Revision, result.BoundarySequence, states)), result.Discarded);
    }

    private Admission<ReportSubscriptionAck> Reports(ReportSubscribeOutcome result, long generation, string id)
    {
        var sub = result.Subscription;
        var ack = new ReportSubscriptionAck(runtime.GatewaySessionId, generation, id, sub?.Revision ?? 0, result.Accepted, sub?.Delivery, result.Rejections);
        return new(sub, ack, result.Rejections.Count == 0 ? result.RejectionCode : null, result.BoundarySequence,
            result.Snapshot.Chunk(1).Select(states =>
                new ReportSnapshotChunk(ack.GatewaySessionId, generation, id, ack.Revision, result.BoundarySequence, states)), result.Discarded);
    }

    private async Task<TAck> RegisterAsync<TKey, TAck>(string connectionId, string? id, IReadOnlyList<TKey>? streams,
        bool reports, bool replace, IClientProxy caller,
        Func<LiveState, long, Admission<TAck>> register, CancellationToken cancellationToken) where TAck : class
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (!connections.TryGetValue(connectionId, out var connection))
        {
            throw Reject(ErrorCodes.ValidationFailed, "The connection is not registered.");
        }

        if (admissionClosed || runtime.Data is not { } data || !runtime.AcceptsSubscriptions)
        {
            throw Reject(ErrorCodes.ProviderUnavailable, "No provider data is available.");
        }

        if (streams is null || string.IsNullOrWhiteSpace(id) || streams.Any(stream => stream is null))
        {
            throw Reject(ErrorCodes.ValidationFailed, "A subscriptionId and a list of stream keys are required.");
        }

        if (AdmissionHookForTests is { } admissionHook)
        {
            await admissionHook().ConfigureAwait(false);
        }

        var limit = reports ? ingestionOptions.Value.MaxReportStreamsPerSubscription : ingestionOptions.Value.MaxSignalStreamsPerSubscription;
        var requested = streams.Distinct().Count();
        Admission<TAck> outcome;
        Registration? previous;
        TaskCompletionSource initialized;
        CancellationTokenSource initialization;
        lock (connection.Sync)
        {
            // Admission is re-checked under the lock that shutdown and disconnect take to clear registrations.
            if (admissionClosed || !runtime.AcceptsSubscriptions)
            {
                throw Reject(ErrorCodes.ProviderUnavailable, "The gateway is not ready.");
            }

            if (connection.Closed)
            {
                throw Reject(ErrorCodes.ValidationFailed, "The connection is closing.");
            }

            connection.Subscriptions.TryGetValue(id, out previous);
            if (!replace && (previous is not null || connection.Requests.ContainsKey(id) || connection.Health.ContainsKey(id)))
            {
                throw Reject(ErrorCodes.DuplicateSubscription, $"Subscription '{id}' already exists on this connection.");
            }
            if (replace && (previous is null || previous.Closing || previous.IsReport != reports))
            {
                throw Reject(ErrorCodes.NotFound, "No matching subscription on this connection.");
            }

            var other = connection.Subscriptions.Values.Where(r => r != previous && r.IsReport == reports).Sum(r => r.StreamCount);
            if (requested > limit - other)
            {
                throw Reject(ErrorCodes.LimitExceeded, $"A connection may select at most {limit} {(reports ? "report" : "signal")} streams.");
            }

            outcome = register(data.Live, connection.Generation);
            if (outcome.Error is { } code)
            {
                throw Reject(code, "The subscription request is invalid.");
            }
            if (outcome.Subscription is null)
            {
                return outcome.Ack;
            }

            var registration = new Registration(outcome.Subscription, requested, connection.Sync);
            initialization = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, registration.Cancellation.Token);
            initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
            initializing.TryAdd(initialized.Task, 0);
            connection.Subscriptions[id] = registration;
        }

        var subscription = outcome.Subscription;
        try
        {
            if (previous is not null)
            {
                previous.StopDelivery();
                if (previous.Loop is { } loop)
                {
                    await loop.ConfigureAwait(false);
                }
                // LiveState seals the old queue. The joined writer owns everything already drained from it.
                var discarded = outcome.Discarded + previous.Undelivered;
                if (discarded > 0)
                {
                    metrics.ObservationsLost(discarded);
                    metrics.DeliveryGap(previous.GapReason ?? "revisionReplaced");
                    var gap = new DeliveryGap(runtime.GatewaySessionId, connection.Generation, id, previous.Subscription.Revision,
                        previous.LastBatch, discarded, previous.GapReason ?? "revisionReplaced", Closed: true);
                    await SendAsync(caller, HubNames.DeliveryGap, id, gap, initialization.Token).ConfigureAwait(false);
                }
            }
            await SendAsync(caller, HubNames.SubscriptionAck, id, outcome.Ack, initialization.Token).ConfigureAwait(false);
            if (subscription.Delivery.IncludeSnapshot)
            {
                foreach (var chunk in outcome.Chunks)
                {
                    await SendAsync(caller, HubNames.Snapshot, id, chunk, initialization.Token).ConfigureAwait(false);
                }

                var complete = new SnapshotComplete(runtime.GatewaySessionId, connection.Generation, id, subscription.Revision, outcome.Boundary);
                await SendAsync(caller, HubNames.SnapshotComplete, id, complete, initialization.Token).ConfigureAwait(false);
            }

            initialization.Token.ThrowIfCancellationRequested();
            StartDelivery(connection, subscription);
            return outcome.Ack;
        }
        catch (OperationCanceledException) when (admissionClosed)
        {
            ReleaseIfCurrent(connectionId, subscription);
            throw Reject(ErrorCodes.ProviderUnavailable, "The gateway is shutting down.");
        }
        catch
        {
            ReleaseIfCurrent(connectionId, subscription, abortConnection: !initialization.IsCancellationRequested);
            throw;
        }
        finally
        {
            initialization.Dispose();
            initialized.SetResult();
            initializing.TryRemove(initialized.Task, out _);
        }
    }

    /// <summary>Releases one subscription of a connection and stops its delivery loop.</summary>
    public bool Unsubscribe(string connectionId, string? subscriptionId)
    {
        if (subscriptionId is null || !connections.TryGetValue(connectionId, out var connection))
        {
            return false;
        }

        HealthRegistration? state;
        lock (connection.Sync)
        {
            connection.Health.Remove(subscriptionId, out state);
        }

        if (state is not null)
        {
            state.Stop();
            return true;
        }

        RequestRegistration? requests;
        lock (connection.Sync)
        {
            connection.Requests.TryGetValue(subscriptionId, out requests);
        }

        if (requests is not null)
        {
            ReleaseRequests(connection, subscriptionId, requests);
            return true;
        }

        Registration? registration;
        lock (connection.Sync)
        {
            if (!connection.Subscriptions.Remove(subscriptionId, out registration))
            {
                return false;
            }

            runtime.Data?.Live.Unsubscribe(registration.Subscription);
        }

        registration.StopDelivery();
        return true;
    }

    /// <summary>Releases every subscription of a closed connection and waits for its delivery loops to end.</summary>
    public async Task DisconnectAsync(string connectionId)
    {
        if (!connections.TryRemove(connectionId, out var connection))
        {
            return;
        }

        metrics.ConnectionClosed();
        var loops = Release(connection, closeConnection: true);
        await Task.WhenAll(loops).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes admission for good and releases every subscription of every connection (shutdown). Connections stay
    /// registered until they close, but can no longer subscribe.
    /// </summary>
    public async Task CloseAllAsync(CancellationToken cancellationToken)
    {
        admissionClosed = true;
        var loops = new List<Task>(releasedAtShutdown);
        foreach (var (_, connection) in connections)
        {
            loops.AddRange(Release(connection, closeConnection: false));
        }

        try
        {
            // Include sends still unwinding after disconnect or BeginShutdown removed their registrations.
            loops.AddRange(initializing.Keys);
            await Task.WhenAll(loops).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            LogCloseIncomplete(logger, ActiveDeliveryLoops);
        }
    }

    private static HubException Reject(string code, string detail) => new($"{code}: {detail}");

    private async Task SendAsync(IClientProxy client, string eventName, string subscriptionId, object payload, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(SendTimeout, time);
        using var send = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            if (SendHookForTests is { } hook)
            {
                await hook(eventName, subscriptionId).WaitAsync(send.Token).ConfigureAwait(false);
            }

            send.Token.ThrowIfCancellationRequested();
            // Let an in-flight transport write unwind on replacement, but bound even a non-cooperative writer.
            await client.SendAsync(eventName, payload, send.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        {
            metrics.SlowConsumer();
            throw new TimeoutException("The subscriber did not accept a hub event within ten seconds.", ex);
        }
    }

    private void StartDelivery(ConnectionState connection, SubscriptionRegistration subscription)
    {
        lock (connection.Sync)
        {
            // The subscription may already have been released (unsubscribe, disconnect or shutdown) while the snapshot was sent.
            if (connection.Closed || subscription.IsClosed ||
                !connection.Subscriptions.TryGetValue(subscription.SubscriptionId, out var registration) ||
                !ReferenceEquals(registration.Subscription, subscription))
            {
                return;
            }

            Interlocked.Increment(ref activeLoops);
            var token = registration.Cancellation.Token;
            var generation = connection.Generation;
            var session = runtime.GatewaySessionId;
            var id = subscription.SubscriptionId;
            var revision = subscription.Revision;
            registration.Loop = Task.Run(() => subscription switch
            {
                LiveReportSubscription reports => DeliverAsync(registration, reports, generation, HubNames.ReportBatch,
                    (sequence, items) => new ReportBatch(session, generation, id, revision, sequence, items), token),
                LiveSubscription signals => DeliverAsync(registration, signals, generation, HubNames.SignalBatch,
                    (sequence, items) => new SignalBatch(session, generation, id, revision, sequence, items), token),
                _ => throw new InvalidOperationException()
            }, CancellationToken.None);
        }
    }

    private async Task DeliverAsync<TKey, T>(Registration registration, LiveSubscription<TKey, T> subscription, long generation, string eventName,
        Func<long, IReadOnlyList<T>, object> batch, CancellationToken cancellationToken) where TKey : notnull
    {
        var connectionId = subscription.ConnectionId;
        var client = hub.Clients.Client(connectionId);
        var latest = subscription.Delivery.Delivery == DeliveryMode.Latest;
        var interval = TimeSpan.FromMilliseconds(subscription.Delivery.IntervalMs ?? 100);
        var maxDelay = TimeSpan.FromMilliseconds(MaxBatchDelayMs);
        var maxReportBytes = ingestionOptions.Value.MaxReportBytes;
        int Envelope(long sequence) => JsonSerializer.SerializeToUtf8Bytes(batch(sequence, []), MoavJson.Options).Length;

        try
        {
            while (await subscription.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                // Latest coalesces for at most one interval, other modes batch for at most 50 ms; both are counted from
                // when the oldest pending observation became pending (however late this loop runs, e.g. after a snapshot
                // or a slow send), so an overdue observation goes out at once. Only ordinary batches flush early when full.
                var delay = BatchTiming.DelayFor(subscription.OldestPendingSince, subscription.PendingCount, time.GetUtcNow(), latest ? interval : maxDelay, latest);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
                }

                // Freeze the eligible window. New arrivals during a long send get their own deadline.
                var remaining = subscription.PendingCount;
                while (remaining > 0)
                {
                    var pendingSince = subscription.OldestPendingSince;
                    var drained = subscription.Drain(Math.Min(remaining, MaxBatchItems));
                    registration.Undelivered = drained.Observations.Count;
                    remaining -= drained.Observations.Count;
                    if (drained.Lost > 0)
                    {
                        // Loss is never silent: seal the queue (admission stops atomically, nothing more is accepted for
                        // this subscription), then report the gap after the last delivered batch and close the
                        // subscription; the client resubscribes with a snapshot. Lost counts the dropped observations,
                        // the ones drained with the loss and everything still queued or dropped until the seal.
                        var seal = registration.Close();
                        await ReportGapAsync(client, generation, registration,
                            drained.Lost + drained.Observations.Count + seal.Total, QueueOverflowReason, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    var plan = BatchPlanner.Plan(drained.Observations, registration.LastBatch + 1, Envelope, maxReportBytes);
                    foreach (var planned in plan.Batches)
                    {
                        await SendAsync(client, eventName, subscription.SubscriptionId,
                            batch(planned.BatchSequence, planned.Observations), cancellationToken).ConfigureAwait(false);
                        registration.LastBatch = planned.BatchSequence;
                        registration.Undelivered -= planned.Observations.Count;
                        metrics.BatchSent(pendingSince is { } since ? time.GetUtcNow() - since : TimeSpan.Zero);
                    }

                    if (plan.Undeliverable.Count > 0)
                    {
                        var seal = registration.Close();
                        await ReportGapAsync(client, generation, registration,
                            plan.Undeliverable.Count + seal.Total, OversizedObservationReason, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (drained.Observations.Count < MaxBatchItems)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Unsubscribed, disconnected or shutting down.
        }
        catch (TimeoutException ex) when (registration.Undelivered > 0 && registration.GapReason is null && !cancellationToken.IsCancellationRequested)
        {
            DeliveryFailed(ex);
            var lost = registration.Undelivered + registration.Close().Total;
            try
            {
                await ReportGapAsync(client, generation, registration,
                    lost, SlowConsumerReason, cancellationToken, abort: true).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                DeliveryFailed(failure);
                ReleaseIfCurrent(connectionId, subscription, abortConnection: true);
            }
        }
        catch (Exception ex)
        {
            DeliveryFailed(ex);
            ReleaseIfCurrent(connectionId, subscription, abortConnection: true);
        }
        finally
        {
            Interlocked.Decrement(ref activeLoops);
        }
    }

    private async Task ReportGapAsync(IClientProxy client, long generation, Registration registration, long lost, string reason, CancellationToken cancellationToken, bool abort = false)
    {
        var subscription = registration.Subscription;
        registration.GapReason = reason;
        registration.Undelivered = lost;
        // Loss is recorded even when the gap cannot be sent.
        metrics.DeliveryGap(reason);
        metrics.ObservationsLost(lost);
        var gap = new DeliveryGap(runtime.GatewaySessionId, generation, subscription.SubscriptionId, subscription.Revision, registration.LastBatch, lost, reason, Closed: true);
        // Keep the registration current until the gap is delivered so a failed send can abort the connection.
        await SendAsync(client, HubNames.DeliveryGap, subscription.SubscriptionId, gap, cancellationToken).ConfigureAwait(false);
        registration.Undelivered = 0;
        if (limiter.Allow("delivery.lost:" + reason))
        {
            LogLost(logger, lost, reason);
        }

        ReleaseIfCurrent(subscription.ConnectionId, subscription, abort);
    }

    /// <summary>
    /// Releases <paramref name="subscription"/> from both registries only if it is still the registered instance, so a
    /// stale delivery loop never removes a replacement subscription that reuses the ID.
    /// </summary>
    private void ReleaseIfCurrent(string connectionId, SubscriptionRegistration subscription, bool abortConnection = false)
    {
        if (!connections.TryGetValue(connectionId, out var connection))
        {
            runtime.Data?.Live.Unsubscribe(subscription);
            return;
        }

        Registration? registration = null;
        lock (connection.Sync)
        {
            if (connection.Subscriptions.TryGetValue(subscription.SubscriptionId, out var current) && ReferenceEquals(current.Subscription, subscription))
            {
                connection.Subscriptions.Remove(subscription.SubscriptionId);
                registration = current;
                connection.Closed |= abortConnection;
            }

            runtime.Data?.Live.Unsubscribe(subscription);
        }

        registration?.StopDelivery();
        if (registration is not null && abortConnection)
        {
            try
            {
                connection.Abort();
            }
            catch (ObjectDisposedException)
            {
                // Disconnect already completed.
            }
        }
    }

    private List<Task> Release(ConnectionState connection, bool closeConnection)
    {
        List<Registration> released;
        List<HealthRegistration> states;
        List<RequestRegistration> requests;
        lock (connection.Sync)
        {
            connection.Closed |= closeConnection;
            released = [.. connection.Subscriptions.Values];
            connection.Subscriptions.Clear();
            states = [.. connection.Health.Values];
            connection.Health.Clear();
            requests = [.. connection.Requests.Values];
            connection.Requests.Clear();
            foreach (var request in requests)
            {
                broker.Unsubscribe(request.Subscription);
            }

            foreach (var registration in released)
            {
                runtime.Data?.Live.Unsubscribe(registration.Subscription);
            }
        }

        var loops = new List<Task>(released.Count);
        foreach (var state in states)
        {
            state.Stop();
            loops.Add(state.Loop);
        }

        foreach (var registration in released)
        {
            registration.StopDelivery();
            if (registration.Loop is { } loop)
            {
                loops.Add(loop);
            }
        }

        foreach (var request in requests)
        {
            request.StopDelivery();
            if (request.Loop is { } loop)
            {
                loops.Add(loop);
            }
        }

        return loops;
    }

    // Exception messages may quote delivered data, so only the type is logged, and repeats are suppressed.
    private void DeliveryFailed(Exception error)
    {
        var type = error.GetType().Name;
        if (limiter.Allow("delivery.failed:" + type))
        {
            LogDeliveryFailed(logger, type);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Subscription lost {Lost} observations ({Reason}); closed with a delivery gap")]
    private static partial void LogLost(ILogger logger, long lost, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Subscription delivery failed ({Failure}); subscription released")]
    private static partial void LogDeliveryFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shutdown deadline reached with {Loops} delivery loops still running")]
    private static partial void LogCloseIncomplete(ILogger logger, int loops);

    private sealed class ConnectionState(string connectionId, long generation, Action abort)
    {
        public string ConnectionId { get; } = connectionId;

        public Dictionary<string, HealthRegistration> Health { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, RequestRegistration> Requests { get; } = new(StringComparer.Ordinal);

        public Action Abort { get; } = abort;

        public Lock Sync { get; } = new();

        public long Generation { get; } = generation;

        public Dictionary<string, Registration> Subscriptions { get; } = new(StringComparer.Ordinal);

        public bool Closed { get; set; }
    }

    private sealed class Registration(SubscriptionRegistration subscription, int streamCount, Lock sync)
    {
        public bool Closing { get; private set; }

        public QueueSeal Close()
        {
            lock (sync)
            {
                Closing = true;
                return Subscription.Seal();
            }
        }

        public bool IsReport => Subscription is LiveReportSubscription;
        public SubscriptionRegistration Subscription { get; } = subscription;

        public int StreamCount { get; } = streamCount;

        public CancellationTokenSource Cancellation { get; } = new();

        public string? GapReason { get; set; }

        public long Undelivered { get; set; }

        public long LastBatch { get; set; }

        public Task? Loop { get; set; }

        // Called exactly once, by whoever removed the registration from its connection (under the connection lock).
        public void StopDelivery()
        {
            Cancellation.Cancel();
            Cancellation.Dispose();
        }
    }
}
