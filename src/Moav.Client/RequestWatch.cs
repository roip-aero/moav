using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Moav.Client.Internal;
using Moav.Contracts.Requests;
using Moav.Contracts.Subscriptions;

namespace Moav.Client;

/// <summary>A notification hint. Refresh through REST when the transport changes or a batch is missing.</summary>
public sealed record RequestUpdate(RequestChanged? Change, bool RequiresRefresh);

/// <summary>A bounded request interest. Disposing it releases only this filter.</summary>
public sealed class RequestWatch : IAsyncDisposable
{
    private readonly Channel<RequestUpdate> queue = Channel.CreateBounded<RequestUpdate>(256);
    private readonly CancellationTokenSource stop = new();
    private readonly Lock gate = new();
    private Task? cancellation;
    private RequestSubscriptionAck? ack;
    private long sequence;

    private readonly TimeSpan cleanupTimeout;
    private readonly TimeProvider clock;

    internal RequestWatch(HubConnection connection, SubscribeRequestsRequest filter, TimeSpan timeout, TimeProvider clock)
    {
        Connection = connection;
        Filter = filter;
        cleanupTimeout = timeout == Timeout.InfiniteTimeSpan ? CommunicationClientOptions.DefaultRequestTimeout : timeout;
        this.clock = clock;
    }

    public ChannelReader<RequestUpdate> Updates => queue.Reader;
    internal HubConnection Connection { get; }
    internal SubscribeRequestsRequest Filter { get; }
    internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal CancellationToken Stopped => stop.Token;
    internal Task Worker { get; set; } = Task.CompletedTask;

    internal void Accept(RequestSubscriptionAck value)
    {
        if (value.Accepted)
        {
            sequence = 0;
            if (ack != null)
            {
                Publish(new(null, true));
            }
            ack = value;
        }
    }

    internal void Changed(RequestChanged change)
    {
        if (ack == null || change.Generation != ack.Generation || change.GatewaySessionId != ack.GatewaySessionId
            || change.BatchSequence <= sequence)
        {
            return;
        }
        Publish(new(change, change.BatchSequence != sequence + 1));
        sequence = change.BatchSequence;
    }

    private void Publish(RequestUpdate update)
    {
        if (!queue.Writer.TryWrite(update))
        {
            Close(new MoavSubscriptionException(Filter.SubscriptionId, MoavSubscriptionException.BufferOverflowCode,
                "Request watch overflowed. Refresh through REST."));
        }
    }

    internal void Close(Exception? error = null)
    {
        lock (gate)
        {
            if (cancellation != null)
            {
                return;
            }
            queue.Writer.TryComplete(error);
            while (queue.Reader.TryRead(out _))
            {
                // Drop buffered hints so no more work is delivered after disposal.
            }
            cancellation = stop.CancelAsync();
        }
    }

    internal async Task FinishAsync()
    {
        Close();
        await cancellation!.ConfigureAwait(false);
        stop.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        try
        {
            await Worker.WaitAsync(cleanupTimeout, clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The client still owns the worker until release or connection loss.
        }
    }
}

public partial interface ICommunicationClient
{
    /// <summary>Watch one filter on the shared connection. Read REST after registration and on refresh hints.</summary>
    Task<RequestWatch> WatchRequestsAsync(IReadOnlyList<string>? requestIds = null, IReadOnlyList<string>? correlationIds = null,
        bool all = false, CancellationToken cancellationToken = default);
}

public sealed partial class CommunicationClient
{
    private readonly ConcurrentDictionary<string, RequestWatch> watches = new(StringComparer.Ordinal);

    public async Task<RequestWatch> WatchRequestsAsync(IReadOnlyList<string>? requestIds = null, IReadOnlyList<string>? correlationIds = null,
        bool all = false, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using var timeout = new CancellationTokenSource(options.RequestTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, lifetime.Token, cancellationToken);
        var (connection, version) = await AcquireConnectionAsync(linked.Token, cancellationToken).ConfigureAwait(false);
        var id = Guid.NewGuid().ToString("N");
        RequestWatch watch;
        lock (gate)
        {
            if (!IsCurrent(connection, version))
            {
                throw new MoavConnectionException("Connection lost before request subscription.");
            }
            watch = new RequestWatch(connection, new(id, requestIds, correlationIds, all), options.RequestTimeout, time);
            watches[id] = watch;
            watch.Worker = RunWatchAsync(watch);
        }
        try
        {
            await watch.Ready.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            return watch;
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await watch.DisposeAsync().ConfigureAwait(false);
            throw new MoavConnectionException("Request subscription timed out.", ex);
        }
        catch
        {
            await watch.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task RunWatchAsync(RequestWatch watch)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var connection = watch.Connection;
        var id = watch.Filter.SubscriptionId;
        var stop = watch.Stopped;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var (active, version) = await AcquireConnectionAsync(stop, stop).ConfigureAwait(false);
                var ended = EpochEndedToken();
                if (active != connection)
                {
                    break;
                }
                if (!IsCurrent(connection, version))
                {
                    continue;
                }
                using var registration = CancellationTokenSource.CreateLinkedTokenSource(stop, ended);
                var release = true;
                try
                {
                    RequestSubscriptionAck ack;
                    using (var timeout = new CancellationTokenSource(options.RequestTimeout, time))
                    using (var invocation = CancellationTokenSource.CreateLinkedTokenSource(registration.Token, timeout.Token))
                    {
                        ack = await connection.InvokeAsync<RequestSubscriptionAck>(HubNames.SubscribeRequests, watch.Filter, invocation.Token).ConfigureAwait(false);
                    }
                    if (!ack.Accepted || ack.SubscriptionId != id)
                    {
                        release = ack.Accepted;
                        throw new MoavSubscriptionException(id, ack.Error?.Code ?? MoavSubscriptionException.ProtocolErrorCode,
                            ack.Error?.Message ?? "Invalid request acknowledgement.");
                    }
                    watch.Ready.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, registration.Token).ConfigureAwait(false);
                }
                catch (Exception) when (ended.IsCancellationRequested || stop.IsCancellationRequested)
                {
                    // A verified replacement transport needs a fresh registration.
                }
                finally
                {
                    if (release)
                    {
                        await ReleaseWatchAsync(connection, version, id, ended).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            var error = ex as MoavException ?? new MoavConnectionException("Request subscription interrupted.", ex);
            Fail(watch.Ready, error);
            watch.Close(error);
        }
        finally
        {
            watch.Ready.TrySetCanceled();
            await watch.FinishAsync().ConfigureAwait(false);
            watches.TryRemove(id, out _);
        }
    }

    private async Task ReleaseWatchAsync(HubConnection connection, long version, string id, CancellationToken ended)
    {
        for (var retry = 0; IsCurrent(connection, version); retry++)
        {
            try
            {
                using var timeout = new CancellationTokenSource(options.RequestTimeout, time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ended, timeout.Token);
                await connection.InvokeAsync<bool>(HubNames.Unsubscribe, id, linked.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!ended.IsCancellationRequested)
            {
                LogReleaseFailed(logger, id, id, retry, ex);
                await ReconnectPolicy.DelayAsync(ReconnectPolicy.NextDelay(retry), time, ended).ConfigureAwait(false);
            }
        }
    }

    private Task CloseWatchesAsync(HubConnection connection, Exception? error)
    {
        var active = watches.Values.Where(w => w.Connection == connection).ToArray();
        foreach (var watch in active)
        {
            watch.Close(error);
        }
        return Task.WhenAll(active.Select(w => w.Worker));
    }
}
