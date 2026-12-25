using Microsoft.AspNetCore.SignalR;
using Moav.Application.Requests.Notifications;
using Moav.Contracts.Errors;
using Moav.Contracts.Identity;
using Moav.Contracts.Requests;
using Moav.Contracts.Subscriptions;

namespace Moav.Gateway.Hubs;

/// <content>
/// Request subscriptions. They share the connection's lock, identity space, send timeout and shutdown with the live
/// subscriptions, and need neither the provider nor its catalog.
/// </content>
internal sealed partial class SubscriptionDispatcher
{
    /// <summary><see cref="DeliveryGap.Reason"/> for a consumer that did not accept an event in time.</summary>
    public const string SlowConsumerReason = "slowConsumer";

    // Request subscriptions cannot be updated in place, so they stay at the first revision.
    private const int RequestSubscriptionRevision = 1;

    public async Task<RequestSubscriptionAck> SubscribeRequestsAsync(
        string connectionId, SubscribeRequestsRequest? request, IClientProxy caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (!connections.TryGetValue(connectionId, out var connection))
        {
            throw Reject(ErrorCodes.ValidationFailed, "The connection is not registered.");
        }

        var id = request?.SubscriptionId;
        RequestSubscriptionAck Ack(RequestError? error) =>
            new(runtime.GatewaySessionId, connection.Generation, id ?? string.Empty, error is null, error);
        RequestSubscriptionAck Refuse(string code, string message) => Ack(new RequestError(code, message));

        if (!TryFilter(request, out var filter, out var problem))
        {
            return Refuse(ErrorCodes.ValidationFailed, problem);
        }

        var limits = requestOptions.Value;
        var ids = filter.RequestIds?.Count ?? filter.CorrelationIds?.Count ?? 0;
        RequestRegistration registration;
        TaskCompletionSource initialized;
        CancellationTokenSource initialization;
        lock (connection.Sync)
        {
            if (admissionClosed || connection.Closed)
            {
                throw Reject(ErrorCodes.ProviderUnavailable, "The connection or the gateway is closing.");
            }

            if (connection.Subscriptions.ContainsKey(id!) || connection.Requests.ContainsKey(id!) || connection.Health.ContainsKey(id!))
            {
                return Refuse(ErrorCodes.DuplicateSubscription, "The subscriptionId already exists on this connection.");
            }

            if (connection.Requests.Count >= limits.MaxSubscriptionsPerConnection)
            {
                return Refuse(ErrorCodes.LimitExceeded,
                    $"A connection may hold at most {limits.MaxSubscriptionsPerConnection} request subscriptions.");
            }

            if (ids > limits.MaxFilterIdsPerConnection - connection.Requests.Values.Sum(r => r.FilterIds))
            {
                return Refuse(ErrorCodes.LimitExceeded,
                    $"A connection may filter on at most {limits.MaxFilterIdsPerConnection} identifiers.");
            }

            registration = new(broker.Subscribe(filter, limits.NotificationQueueCapacity), ids);
            connection.Requests.Add(id!, registration);
            initialization = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, registration.Cancellation.Token);
            initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
            initializing.TryAdd(initialized.Task, 0);
        }

        try
        {
            var ack = Ack(null);
            // Notifications committed from here on are queued, and sent only after the acknowledgement.
            await SendAsync(caller, HubNames.RequestSubscriptionAck, id!, ack, initialization.Token).ConfigureAwait(false);
            lock (connection.Sync)
            {
                if (!connection.Closed && connection.Requests.TryGetValue(id!, out var current) && ReferenceEquals(current, registration))
                {
                    Interlocked.Increment(ref activeLoops);
                    var token = registration.Cancellation.Token;
                    registration.Loop = Task.Run(() => DeliverRequestsAsync(connection, id!, registration, token), CancellationToken.None);
                }
            }

            return ack;
        }
        catch
        {
            ReleaseRequests(connection, id!, registration, abortConnection: !initialization.IsCancellationRequested);
            throw;
        }
        finally
        {
            initialization.Dispose();
            initialized.SetResult();
            initializing.TryRemove(initialized.Task, out _);
        }
    }

    private static bool TryFilter(
        SubscribeRequestsRequest? request,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RequestNotificationFilter? filter,
        out string problem)
    {
        filter = null;
        problem = string.Empty;
        if (request is null || !IsIdentifier(request.SubscriptionId))
        {
            problem = "A subscriptionId of 1 to 256 characters is required.";
            return false;
        }

        var requestIds = request.RequestIds is { Count: > 0 } r ? r : null;
        var correlationIds = request.CorrelationIds is { Count: > 0 } c ? c : null;
        if ((requestIds is null ? 0 : 1) + (correlationIds is null ? 0 : 1) + (request.All ? 1 : 0) != 1)
        {
            problem = "Exactly one filter is required.";
            return false;
        }

        if ((requestIds ?? correlationIds)?.All(IsIdentifier) == false)
        {
            problem = "Every identifier must have 1 to 256 characters.";
            return false;
        }

        filter = new(
            requestIds?.ToHashSet(StringComparer.Ordinal), correlationIds?.ToHashSet(StringComparer.Ordinal), request.All);
        return true;
    }

    private static bool IsIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= ResourceId.MaxLength;

    private async Task DeliverRequestsAsync(
        ConnectionState connection, string id, RequestRegistration registration, CancellationToken cancellationToken)
    {
        var client = hub.Clients.Client(connection.ConnectionId);
        var subscription = registration.Subscription;
        long sent = 0;
        try
        {
            while (true)
            {
                var more = await subscription.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (subscription.Overflowed)
                {
                    await ReportRequestGapAsync(client, connection, id, sent, subscription.Seal(), QueueOverflowReason, cancellationToken)
                        .ConfigureAwait(false);
                    ReleaseRequests(connection, id, registration);
                    return;
                }

                if (!more)
                {
                    return;
                }

                if (!subscription.TryRead(out var notification))
                {
                    continue;
                }

                var committed = notification.Committed;
                var changed = new RequestChanged(
                    runtime.GatewaySessionId, connection.Generation, id, sent + 1, notification.RequestId, notification.OperationId,
                    committed.Revision, committed.Timestamp, committed.Status, committed.HasResult, notification.CorrelationId,
                    committed.Progress);
                try
                {
                    await SendAsync(client, HubNames.RequestChanged, id, changed, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException error)
                {
                    DeliveryFailed(error);
                    await ReportRequestGapAsync(client, connection, id, sent, 1 + subscription.Seal(), SlowConsumerReason, cancellationToken)
                        .ConfigureAwait(false);
                    ReleaseRequests(connection, id, registration, abortConnection: true);
                    return;
                }

                sent++;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Unsubscribed, disconnected or shutting down.
        }
        catch (Exception error)
        {
            DeliveryFailed(error);
            ReleaseRequests(connection, id, registration, abortConnection: true);
        }
        finally
        {
            Interlocked.Decrement(ref activeLoops);
        }
    }

    private async Task ReportRequestGapAsync(IClientProxy client, ConnectionState connection, string id, long afterSequence,
        long lost, string reason, CancellationToken cancellationToken)
    {
        var gap = new DeliveryGap(runtime.GatewaySessionId, connection.Generation, id, RequestSubscriptionRevision, afterSequence,
            lost, reason, Closed: true);
        metrics.DeliveryGap(reason);
        await SendAsync(client, HubNames.DeliveryGap, id, gap, cancellationToken).ConfigureAwait(false);
        if (limiter.Allow("notifications.lost:" + reason))
        {
            LogNotificationsLost(logger, lost, reason);
        }
    }

    // Releases only the given instance, so a stale loop never removes a replacement that reuses the ID.
    private void ReleaseRequests(ConnectionState connection, string id, RequestRegistration registration, bool abortConnection = false)
    {
        lock (connection.Sync)
        {
            if (!connection.Requests.TryGetValue(id, out var current) || !ReferenceEquals(current, registration))
            {
                return;
            }

            connection.Requests.Remove(id);
            connection.Closed |= abortConnection;
            broker.Unsubscribe(registration.Subscription);
        }

        registration.StopDelivery();
        if (abortConnection)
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Request subscription lost {Lost} notifications ({Reason}); closed with a delivery gap")]
    private static partial void LogNotificationsLost(ILogger logger, long lost, string reason);

    private sealed class RequestRegistration(RequestNotificationSubscription subscription, int filterIds)
    {
        public RequestNotificationSubscription Subscription { get; } = subscription;

        public int FilterIds { get; } = filterIds;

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
