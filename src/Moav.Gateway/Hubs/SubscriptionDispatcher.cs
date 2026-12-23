using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Application.Live;
using Moav.Contracts.Errors;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Diagnostics;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Hubs;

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
    IHubContext<CommunicationHub> hub,
    IOptions<IngestionOptions> ingestionOptions,
    TimeProvider time,
    GatewayMetrics metrics,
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

    /// <summary>Test hook awaited before every event sent for a subscription: (event name, subscription ID).</summary>
    internal Func<string, string, Task>? SendHookForTests { get; set; }

    /// <summary>Test hook awaited by <see cref="SubscribeAsync"/> after its preliminary checks, before it takes the connection lock.</summary>
    internal Func<Task>? AdmissionHookForTests { get; set; }

    /// <summary>
    /// Registers a connection and assigns its gateway-wide monotonic generation. <paramref name="abort"/> closes the
    /// connection; during shutdown it is called at once and the connection is not registered.
    /// </summary>
    public long Connect(string connectionId, Action abort)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        ArgumentNullException.ThrowIfNull(abort);
        var generation = Interlocked.Increment(ref generations);
        if (shuttingDown)
        {
            abort();
            return generation;
        }

        if (connections.TryAdd(connectionId, new ConnectionState(generation, abort)))
        {
            metrics.ConnectionOpened();

            // Shutdown may have begun between the check and the registration.
            if (shuttingDown)
            {
                abort();
            }
        }

        return generation;
    }

    /// <summary>
    /// Called when the application starts stopping: closes admission for good, stops every delivery loop and aborts
    /// every hub connection, including any that connects later. Clients with automatic reconnect would otherwise
    /// reconnect at once and hold the server open until the host's shutdown deadline.
    /// </summary>
    public void BeginShutdown()
    {
        shuttingDown = true;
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

    /// <summary>
    /// Validates and registers a subscription. Per-stream problems produce a rejected acknowledgement with every reason and
    /// register nothing; request-level problems throw <see cref="HubException"/> whose message starts with the error code.
    /// On acceptance the <c>SubscriptionAck</c> event is sent to <paramref name="caller"/> first, then (when requested)
    /// <c>Snapshot</c> chunks and <c>SnapshotComplete</c>; only then does the delivery loop start.
    /// </summary>
    public async Task<SubscriptionAck> SubscribeAsync(
        string connectionId,
        SubscribeSignalsRequest? request,
        IClientProxy caller,
        CancellationToken cancellationToken)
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

        if (request is null || string.IsNullOrWhiteSpace(request.SubscriptionId) || request.Streams.Any(stream => stream is null))
        {
            throw Reject(ErrorCodes.ValidationFailed, "A subscriptionId and a list of stream keys are required.");
        }

        if (AdmissionHookForTests is { } admissionHook)
        {
            await admissionHook().ConfigureAwait(false);
        }

        var limit = ingestionOptions.Value.MaxSignalStreamsPerSubscription;
        var requested = request.Streams.Distinct().Count();
        SubscribeOutcome outcome;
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

            if (connection.Subscriptions.ContainsKey(request.SubscriptionId))
            {
                throw Reject(ErrorCodes.DuplicateSubscription, $"Subscription '{request.SubscriptionId}' already exists on this connection.");
            }

            if (connection.StreamCount + requested > limit)
            {
                throw Reject(ErrorCodes.LimitExceeded, $"A connection may select at most {limit} signal streams; {connection.StreamCount} are selected and {requested} were requested.");
            }

            outcome = data.Live.Subscribe(connectionId, request);
            if (!outcome.Accepted)
            {
                if (outcome.Rejections.Count > 0)
                {
                    return new SubscriptionAck(runtime.GatewaySessionId, connection.Generation, request.SubscriptionId, 0, false, null, outcome.Rejections);
                }

                var code = outcome.RejectionCode ?? ErrorCodes.ValidationFailed;
                throw Reject(code, code switch
                {
                    ErrorCodes.DuplicateSubscription => $"Subscription '{request.SubscriptionId}' already exists on this connection.",
                    ErrorCodes.LimitExceeded => $"A subscription may select at most {limit} signal streams.",
                    _ => "The subscription request is invalid.",
                });
            }

            var registration = new Registration(outcome.Subscription!, requested);
            initialization = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, registration.Cancellation.Token);
            initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
            initializing.TryAdd(initialized.Task, 0);
            connection.Subscriptions.Add(request.SubscriptionId, registration);
            connection.StreamCount += requested;
        }

        // Event order (api.md): SubscriptionAck, then Snapshot* and SnapshotComplete when requested, then live batches.
        var subscription = outcome.Subscription!;
        var ack = new SubscriptionAck(runtime.GatewaySessionId, connection.Generation, subscription.SubscriptionId, subscription.Revision, true, subscription.Delivery, []);
        try
        {
            await SendAsync(caller, HubNames.SubscriptionAck, subscription.SubscriptionId, ack, initialization.Token).ConfigureAwait(false);
            if (request.IncludeSnapshot)
            {
                await SendSnapshotAsync(caller, connection.Generation, subscription, outcome, initialization.Token).ConfigureAwait(false);
            }

            initialization.Token.ThrowIfCancellationRequested();
            StartDelivery(connectionId, connection, subscription);
            return ack;
        }
        catch (OperationCanceledException) when (admissionClosed)
        {
            ReleaseIfCurrent(connectionId, subscription);
            throw Reject(ErrorCodes.ProviderUnavailable, "The gateway is shutting down.");
        }
        catch
        {
            ReleaseIfCurrent(connectionId, subscription);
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

        Registration? registration;
        lock (connection.Sync)
        {
            if (!connection.Subscriptions.Remove(subscriptionId, out registration))
            {
                return false;
            }

            connection.StreamCount -= registration.StreamCount;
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

    private static IEnumerable<SnapshotChunk> Chunk(string sessionId, long generation, LiveSubscription subscription, SubscribeOutcome outcome)
    {
        var states = outcome.Snapshot;
        var offset = 0;
        do
        {
            var count = Math.Min(MaxSnapshotChunkStates, states.Count - offset);
            yield return new SnapshotChunk(
                sessionId,
                generation,
                subscription.SubscriptionId,
                subscription.Revision,
                outcome.BoundarySequence,
                states.Skip(offset).Take(count).ToList());
            offset += count;
        }
        while (offset < states.Count);
    }

    private async Task SendAsync(IClientProxy client, string eventName, string subscriptionId, object payload, CancellationToken cancellationToken)
    {
        if (SendHookForTests is { } hook)
        {
            await hook(eventName, subscriptionId).ConfigureAwait(false);
        }

        // A subscription released meanwhile (unsubscribe, disconnect, shutdown) sends nothing more.
        cancellationToken.ThrowIfCancellationRequested();
        await client.SendAsync(eventName, payload, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendSnapshotAsync(IClientProxy caller, long generation, LiveSubscription subscription, SubscribeOutcome outcome, CancellationToken cancellationToken)
    {
        // Always at least one chunk, even when the snapshot is empty.
        foreach (var chunk in Chunk(runtime.GatewaySessionId, generation, subscription, outcome))
        {
            await SendAsync(caller, HubNames.Snapshot, subscription.SubscriptionId, chunk, cancellationToken).ConfigureAwait(false);
        }

        var complete = new SnapshotComplete(runtime.GatewaySessionId, generation, subscription.SubscriptionId, subscription.Revision, outcome.BoundarySequence);
        await SendAsync(caller, HubNames.SnapshotComplete, subscription.SubscriptionId, complete, cancellationToken).ConfigureAwait(false);
    }

    private void StartDelivery(string connectionId, ConnectionState connection, LiveSubscription subscription)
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
            registration.Loop = Task.Run(() => DeliverAsync(connectionId, connection.Generation, subscription, token), CancellationToken.None);
        }
    }

    private async Task DeliverAsync(string connectionId, long generation, LiveSubscription subscription, CancellationToken cancellationToken)
    {
        long batchSequence = 0;
        var client = hub.Clients.Client(connectionId);
        var latest = subscription.Delivery.Delivery == DeliveryMode.Latest;
        var interval = TimeSpan.FromMilliseconds(subscription.Delivery.IntervalMs ?? 100);
        var maxDelay = TimeSpan.FromMilliseconds(MaxBatchDelayMs);
        var maxReportBytes = ingestionOptions.Value.MaxReportBytes;
        int Envelope(long sequence) => JsonSerializer.SerializeToUtf8Bytes(
            new SignalBatch(runtime.GatewaySessionId, generation, subscription.SubscriptionId, subscription.Revision, sequence, []),
            MoavJson.Options).Length;

        try
        {
            while (await subscription.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                // Latest coalesces for at most one interval, other modes batch for at most 50 ms; both are counted from
                // when the oldest pending observation became pending (however late this loop runs, e.g. after a snapshot
                // or a slow send), so an overdue observation goes out at once, as does a full batch.
                var delay = BatchTiming.DelayFor(subscription.OldestPendingSince, subscription.PendingCount, time.GetUtcNow(), latest ? interval : maxDelay);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
                }

                while (true)
                {
                    var drained = subscription.Drain(MaxBatchItems);
                    if (drained.Lost > 0)
                    {
                        // Loss is never silent: seal the queue (admission stops atomically, nothing more is accepted for
                        // this subscription), then report the gap after the last delivered batch and close the
                        // subscription; the client resubscribes with a snapshot. Lost counts the dropped observations,
                        // the ones drained with the loss and everything still queued or dropped until the seal.
                        var seal = subscription.Seal();
                        await ReportGapAsync(client, connectionId, generation, subscription, batchSequence,
                            drained.Lost + drained.Observations.Count + seal.Total, QueueOverflowReason, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    var plan = BatchPlanner.Plan(drained.Observations, batchSequence + 1, Envelope, maxReportBytes);
                    foreach (var planned in plan.Batches)
                    {
                        var batch = new SignalBatch(
                            runtime.GatewaySessionId,
                            generation,
                            subscription.SubscriptionId,
                            subscription.Revision,
                            planned.BatchSequence,
                            planned.Observations);
                        await SendAsync(client, HubNames.SignalBatch, subscription.SubscriptionId, batch, cancellationToken).ConfigureAwait(false);
                        batchSequence = planned.BatchSequence;
                        metrics.BatchSent();
                    }

                    if (plan.Undeliverable.Count > 0)
                    {
                        var seal = subscription.Seal();
                        await ReportGapAsync(client, connectionId, generation, subscription, batchSequence,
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
        catch (Exception ex)
        {
            LogDeliveryFailed(logger, ex);
            ReleaseIfCurrent(connectionId, subscription, abortConnection: true);
        }
        finally
        {
            Interlocked.Decrement(ref activeLoops);
        }
    }

    private async Task ReportGapAsync(IClientProxy client, string connectionId, long generation, LiveSubscription subscription, long lastBatch, long lost, string reason, CancellationToken cancellationToken)
    {
        LogLost(logger, lost, reason);
        metrics.ObservationsLost(lost);
        var gap = new DeliveryGap(runtime.GatewaySessionId, generation, subscription.SubscriptionId, subscription.Revision, lastBatch, lost, reason, Closed: true);
        // Keep the registration current until the gap is delivered so a failed send can abort the connection.
        await SendAsync(client, HubNames.DeliveryGap, subscription.SubscriptionId, gap, cancellationToken).ConfigureAwait(false);
        ReleaseIfCurrent(connectionId, subscription);
    }

    /// <summary>
    /// Releases <paramref name="subscription"/> from both registries only if it is still the registered instance, so a
    /// stale delivery loop never removes a replacement subscription that reuses the ID.
    /// </summary>
    private void ReleaseIfCurrent(string connectionId, LiveSubscription subscription, bool abortConnection = false)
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
                connection.StreamCount -= current.StreamCount;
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
        lock (connection.Sync)
        {
            connection.Closed |= closeConnection;
            released = [.. connection.Subscriptions.Values];
            connection.Subscriptions.Clear();
            connection.StreamCount = 0;
            foreach (var registration in released)
            {
                runtime.Data?.Live.Unsubscribe(registration.Subscription);
            }
        }

        var loops = new List<Task>(released.Count);
        foreach (var registration in released)
        {
            registration.StopDelivery();
            if (registration.Loop is { } loop)
            {
                loops.Add(loop);
            }
        }

        return loops;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Subscription lost {Lost} observations ({Reason}); closed with a delivery gap")]
    private static partial void LogLost(ILogger logger, long lost, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Signal delivery failed; subscription released")]
    private static partial void LogDeliveryFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shutdown deadline reached with {Loops} delivery loops still running")]
    private static partial void LogCloseIncomplete(ILogger logger, int loops);

    private sealed class ConnectionState(long generation, Action abort)
    {
        public Action Abort { get; } = abort;

        public Lock Sync { get; } = new();

        public long Generation { get; } = generation;

        public Dictionary<string, Registration> Subscriptions { get; } = new(StringComparer.Ordinal);

        public int StreamCount { get; set; }

        public bool Closed { get; set; }
    }

    private sealed class Registration(LiveSubscription subscription, int streamCount)
    {
        public LiveSubscription Subscription { get; } = subscription;

        public int StreamCount { get; } = streamCount;

        public CancellationTokenSource Cancellation { get; } = new();

        public Task? Loop { get; set; }

        // Called exactly once, by whoever removed the registration from its connection (under the connection lock).
        public void StopDelivery()
        {
            Cancellation.Cancel();
            Cancellation.Dispose();
        }
    }
}
