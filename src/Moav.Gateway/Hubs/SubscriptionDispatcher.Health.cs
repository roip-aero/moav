using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Moav.Contracts.Errors;
using Moav.Contracts.Subscriptions;
using Moav.Contracts.System;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Hubs;

internal sealed partial class SubscriptionDispatcher
{
    public Task<SubscriptionAck> SubscribeHealthAsync(string connectionId, SubscribeHealthRequest? request,
        IClientProxy caller, CancellationToken cancellationToken)
    {
        if (request is null || !IsIdentifier(request.SubscriptionId) || !connections.TryGetValue(connectionId, out var connection))
        {
            throw Reject(ErrorCodes.ValidationFailed, "A registered connection and valid subscriptionId are required.");
        }

        var id = request.SubscriptionId;
        lock (connection.Sync)
        {
            if (admissionClosed || connection.Closed)
            {
                throw Reject(ErrorCodes.ProviderUnavailable, "The gateway or connection is closing.");
            }

            if (connection.Health.ContainsKey(id) || connection.Subscriptions.ContainsKey(id) || connection.Requests.ContainsKey(id))
            {
                throw Reject(ErrorCodes.DuplicateSubscription, "The subscriptionId already exists on this connection.");
            }

            if (connection.Health.Count >= requestOptions.Value.MaxSubscriptionsPerConnection)
            {
                throw Reject(ErrorCodes.LimitExceeded, "Health subscription limit reached.");
            }

            var state = new HealthRegistration(runtime, cancellationToken);
            connection.Health.Add(id, state);
            Interlocked.Increment(ref activeLoops);
            var token = state.Cancellation.Token;
            state.Loop = Task.Run(() => DeliverHealthAsync(connection, id, state, caller, token), CancellationToken.None);
            return state.Initialized.Task;
        }
    }

    private async Task DeliverHealthAsync(ConnectionState connection, string id, HealthRegistration state,
        IClientProxy caller, CancellationToken token)
    {
        try
        {
            var ack = new SubscriptionAck(runtime.GatewaySessionId, connection.Generation, id, 1, true, null, []);
            await SendAsync(caller, HubNames.SubscriptionAck, id, ack, token).ConfigureAwait(false);
            state.Initialized.TrySetResult(ack);
            var client = hub.Clients.Client(connection.ConnectionId);
            // Store availability has no change event. Reconcile it periodically through the same bounded queue.
            var interval = TimeSpan.FromSeconds(1);
            using var timer = time.CreateTimer(_ => state.Signal(), null, interval, interval);
            SystemHealth? previous = null;
            do
            {
                var current = health.Current();
                if (previous is null || previous.Components != current.Components || !previous.Sources.SequenceEqual(current.Sources))
                {
                    var change = new HealthChanged(runtime.GatewaySessionId, connection.Generation, id, current);
                    await SendAsync(client, HubNames.HealthChanged, id, change, token).ConfigureAwait(false);
                    previous = current;
                }

                await state.Pending.Reader.ReadAsync(token).ConfigureAwait(false);
            }
            while (!token.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            state.Initialized.TrySetCanceled(token);
        }
        catch (Exception error)
        {
            state.Initialized.TrySetException(error);
            LogDeliveryFailed(logger, error);
            lock (connection.Sync)
            {
                if (!connection.Health.TryGetValue(id, out var active) || active != state)
                {
                    return;
                }

                connection.Health.Remove(id);
                connection.Closed = true;
            }

            state.Stop();
            connection.Abort();
        }
        finally
        {
            Interlocked.Decrement(ref activeLoops);
        }
    }

    private sealed class HealthRegistration
    {
        private readonly GatewayRuntime runtime;

        public HealthRegistration(GatewayRuntime runtime, CancellationToken token)
        {
            this.runtime = runtime;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            runtime.HealthChanged += Signal;
        }

        public TaskCompletionSource<SubscriptionAck> Initialized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Cancellation { get; }
        public Task Loop { get; set; } = Task.CompletedTask;

        // A single dirty bit represents every component. The reader always takes a complete fresh snapshot.
        public Channel<bool> Pending { get; } = Channel.CreateBounded<bool>(1);

        public void Signal() => Pending.Writer.TryWrite(true);

        public void Stop()
        {
            runtime.HealthChanged -= Signal;
            Cancellation.Cancel();
            Cancellation.Dispose();
        }
    }
}
