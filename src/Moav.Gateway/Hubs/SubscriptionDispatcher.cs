using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Application.Live;
using Moav.Contracts.Errors;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Diagnostics;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Hubs;

/// <summary>
/// Application-facing side of <see cref="CommunicationHub"/>: connection generations, per-connection limits, subscription
/// registration in <see cref="LiveState"/>, snapshot transmission and one delivery loop per subscription.
/// </summary>
/// <remarks>
/// Every registration made here is released on unsubscribe, on disconnect, on a send failure and at shutdown, so
/// <see cref="LiveState.SubscriptionCount"/>, <see cref="LiveState.InterestedStreamCount"/> and
/// <see cref="ActiveDeliveryLoops"/> return to zero once clients are gone.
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
    public const int MaxBatchItems = 500;

    /// <summary>Maximum batching delay once an observation is eligible, in milliseconds (api.md delivery limits).</summary>
    public const int MaxBatchDelayMs = 50;

    /// <summary>Maximum states per <see cref="SnapshotChunk"/>.</summary>
    public const int MaxSnapshotChunkStates = 100;

    private readonly ConcurrentDictionary<string, ConnectionState> connections = new(StringComparer.Ordinal);
    private long generations;
    private int activeLoops;

    /// <summary>Delivery loops that have not yet finished.</summary>
    public int ActiveDeliveryLoops => Volatile.Read(ref activeLoops);

    /// <summary>Registered hub connections.</summary>
    public int ConnectionCount => connections.Count;

    /// <summary>Registers a connection and assigns its gateway-wide monotonic generation.</summary>
    public long Connect(string connectionId)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        var generation = Interlocked.Increment(ref generations);
        if (connections.TryAdd(connectionId, new ConnectionState(generation)))
        {
            metrics.ConnectionOpened();
        }

        return generation;
    }

    /// <summary>
    /// Validates and registers a subscription. Per-stream problems produce a rejected acknowledgement with every reason and
    /// register nothing; request-level problems throw <see cref="HubException"/> whose message starts with the error code.
    /// When a snapshot is requested, <c>Snapshot</c> chunks and <c>SnapshotComplete</c> are sent to <paramref name="caller"/>
    /// before the delivery loop starts.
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

        if (runtime.Data is not { } data || !runtime.AcceptsSubscriptions)
        {
            throw Reject(ErrorCodes.ProviderUnavailable, "No provider data is available.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.SubscriptionId) || request.Streams.Any(stream => stream is null))
        {
            throw Reject(ErrorCodes.ValidationFailed, "A subscriptionId and a list of stream keys are required.");
        }

        var limit = ingestionOptions.Value.MaxSignalStreamsPerSubscription;
        var requested = request.Streams.Distinct().Count();
        SubscribeOutcome outcome;
        lock (connection.Sync)
        {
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
            if (outcome.Accepted)
            {
                connection.Subscriptions.Add(request.SubscriptionId, new Registration(outcome.Subscription!, requested));
                connection.StreamCount += requested;
            }
        }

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

        var subscription = outcome.Subscription!;
        if (request.IncludeSnapshot)
        {
            try
            {
                await SendSnapshotAsync(caller, connection.Generation, subscription, outcome, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Unsubscribe(connectionId, request.SubscriptionId);
                throw;
            }
        }

        StartDelivery(connectionId, connection, subscription);
        return new SubscriptionAck(runtime.GatewaySessionId, connection.Generation, subscription.SubscriptionId, subscription.Revision, true, subscription.Delivery, []);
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
        }

        runtime.Data?.Live.Unsubscribe(connectionId, subscriptionId);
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
        var loops = Release(connectionId, connection, closeConnection: true);
        await Task.WhenAll(loops).ConfigureAwait(false);
    }

    /// <summary>Releases every subscription of every connection (shutdown). Connections stay registered until they close.</summary>
    public async Task CloseAllAsync(CancellationToken cancellationToken)
    {
        var loops = new List<Task>();
        foreach (var (connectionId, connection) in connections)
        {
            loops.AddRange(Release(connectionId, connection, closeConnection: false));
        }

        try
        {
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

    private async Task SendSnapshotAsync(IClientProxy caller, long generation, LiveSubscription subscription, SubscribeOutcome outcome, CancellationToken cancellationToken)
    {
        // Always at least one chunk, even when the snapshot is empty.
        foreach (var chunk in Chunk(runtime.GatewaySessionId, generation, subscription, outcome))
        {
            await caller.SendAsync(HubNames.Snapshot, chunk, cancellationToken).ConfigureAwait(false);
        }

        var complete = new SnapshotComplete(runtime.GatewaySessionId, generation, subscription.SubscriptionId, subscription.Revision, outcome.BoundarySequence);
        await caller.SendAsync(HubNames.SnapshotComplete, complete, cancellationToken).ConfigureAwait(false);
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
        try
        {
            while (await subscription.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                // Latest coalesces for one interval; other modes batch for at most 50 ms unless a full batch is waiting.
                var delay = latest ? interval
                    : subscription.PendingCount >= MaxBatchItems ? TimeSpan.Zero
                    : TimeSpan.FromMilliseconds(MaxBatchDelayMs);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
                }

                while (true)
                {
                    var drained = subscription.Drain(MaxBatchItems);
                    if (drained.Lost > 0)
                    {
                        // TODO(api.md DeliveryGap): emit a DeliveryGap event once the contract exists; until then the loss
                        // is logged and counted so it is never silent.
                        LogLost(logger, drained.Lost);
                        metrics.ObservationsLost(drained.Lost);
                    }

                    if (drained.Observations.Count == 0)
                    {
                        break;
                    }

                    var batch = new SignalBatch(
                        runtime.GatewaySessionId,
                        generation,
                        subscription.SubscriptionId,
                        subscription.Revision,
                        ++batchSequence,
                        drained.Observations);
                    await client.SendAsync(HubNames.SignalBatch, batch, cancellationToken).ConfigureAwait(false);
                    metrics.BatchSent();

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
            Unsubscribe(connectionId, subscription.SubscriptionId);
        }
        finally
        {
            Interlocked.Decrement(ref activeLoops);
        }
    }

    private List<Task> Release(string connectionId, ConnectionState connection, bool closeConnection)
    {
        List<Registration> released;
        lock (connection.Sync)
        {
            connection.Closed |= closeConnection;
            released = [.. connection.Subscriptions.Values];
            connection.Subscriptions.Clear();
            connection.StreamCount = 0;
        }

        runtime.Data?.Live.RemoveConnection(connectionId);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Subscriber queue overflow dropped {Lost} observations")]
    private static partial void LogLost(ILogger logger, long lost);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Signal delivery failed; subscription released")]
    private static partial void LogDeliveryFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shutdown deadline reached with {Loops} delivery loops still running")]
    private static partial void LogCloseIncomplete(ILogger logger, int loops);

    private sealed class ConnectionState(long generation)
    {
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

        // Called exactly once, by whoever removed the registration from its connection.
        public void StopDelivery()
        {
            Cancellation.Cancel();
            Cancellation.Dispose();
        }
    }
}
