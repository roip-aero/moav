using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Moav.Contracts.System;

namespace Moav.Client.Internal;

/// <summary>Handle state and latest-value delivery. The client owns the gateway registration (<see cref="Worker"/>).</summary>
internal sealed class HealthSubscription : IHealthSubscription
{
    // One slot: health is complete replacement state, so only the newest one is worth keeping.
    private readonly Channel<SystemHealth> latest = Channel.CreateBounded<SystemHealth>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock gate = new();
    private readonly TimeSpan cleanupTimeout;
    private readonly TimeProvider clock;
    private Task? cancellation;
    private SubscriptionStatus status = SubscriptionStatus.Pending;
    private SystemHealth? current;
    private Exception? failure;
    private long events;

    public HealthSubscription(HubConnection connection, Func<SystemHealth, CancellationToken, Task> onChange, TimeSpan timeout,
        TimeProvider clock, Action<Exception> callbackFailed)
    {
        Connection = connection;
        cleanupTimeout = timeout == Timeout.InfiniteTimeSpan ? CommunicationClientOptions.DefaultRequestTimeout : timeout;
        this.clock = clock;
        Stopped = stop.Token;
        // Never awaited: a callback that does not return must not hold up disposal.
        var token = Stopped;
        _ = Task.Run(() => DeliverAsync(onChange, callbackFailed, token), CancellationToken.None);
    }

    public HubConnection Connection { get; }

    public CancellationToken Stopped { get; }

    public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Worker { get; set; } = Task.CompletedTask;

    public SubscriptionStatus Status
    {
        get
        {
            lock (gate)
            {
                return status;
            }
        }
    }

    public SystemHealth? Current => Volatile.Read(ref current);

    public Exception? Failure
    {
        get
        {
            lock (gate)
            {
                return failure;
            }
        }
    }

    public Task Completion => completion.Task;

    /// <summary>Hub events accepted so far.</summary>
    public long Events => Interlocked.Read(ref events);

    public void Set(SubscriptionStatus value)
    {
        lock (gate)
        {
            if (cancellation is null)
            {
                status = value;
            }
        }
    }

    public void Changed(SystemHealth health)
    {
        lock (gate)
        {
            Interlocked.Increment(ref events);
            latest.Writer.TryWrite(health);
        }
    }

    public void OfferIfNoEventSince(long seen, SystemHealth health)
    {
        lock (gate)
        {
            if (events == seen)
            {
                latest.Writer.TryWrite(health);
            }
        }
    }

    public void Close(Exception? error = null)
    {
        lock (gate)
        {
            if (cancellation is not null)
            {
                return;
            }

            failure = error;
            status = error is null ? SubscriptionStatus.Closed : SubscriptionStatus.Faulted;
            latest.Writer.TryComplete();
            // Never awaited or disposed: consumer code may be attached to the token or still using it.
            cancellation = stop.CancelAsync();
        }

        if (error is null)
        {
            Ready.TrySetCanceled();
            completion.TrySetResult();
        }
        else
        {
            Ready.TrySetException(error);
            completion.TrySetException(error);
            // Observed here, so a consumer that never awaits these does not raise UnobservedTaskException.
            _ = Ready.Task.Exception;
            _ = completion.Task.Exception;
        }
    }

    public async Task UnsubscribeAsync(CancellationToken cancellationToken = default)
    {
        Close();
        await Worker.WaitAsync(cancellationToken).ConfigureAwait(false);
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

    private static bool Same(SystemHealth? left, SystemHealth right) =>
        left is not null && left.Status == right.Status && left.Components == right.Components && left.Sources.SequenceEqual(right.Sources);

    private async Task DeliverAsync(Func<SystemHealth, CancellationToken, Task> onChange, Action<Exception> callbackFailed,
        CancellationToken token)
    {
        await foreach (var health in latest.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            if (token.IsCancellationRequested || Same(current, health))
            {
                continue;
            }

            Volatile.Write(ref current, health);
            try
            {
                await onChange(health, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    callbackFailed(ex);
                }
            }
        }
    }
}
