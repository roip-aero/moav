using Moav.Contracts.Requests;

namespace Moav.Client;

/// <summary>A durable identity and its latest authoritative state. Waits never cancel server work.</summary>
public sealed class RequestHandle : IAsyncDisposable
{
    private readonly CommunicationClient client;
    private readonly TimeProvider time;
    private readonly CancellationToken lifetime;
    private readonly SemaphoreSlim waiting = new(1, 1);
    private RequestDetail? current;
    private readonly CancellationTokenSource closed = new();
    private readonly Lock gate = new();
    private Task? disposal;

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            return new(disposal ??= StopAsync());
        }
    }

    private async Task StopAsync()
    {
        await closed.CancelAsync().ConfigureAwait(false);
        await waiting.WaitAsync().ConfigureAwait(false);
        waiting.Dispose();
        closed.Dispose();
    }

    internal RequestHandle(CommunicationClient client, RequestAccepted accepted, TimeProvider time, CancellationToken lifetime)
    {
        this.client = client;
        Acceptance = accepted;
        this.time = time;
        this.lifetime = lifetime;
    }

    public RequestAccepted Acceptance { get; }
    public string RequestId => Acceptance.RequestId;
    public RequestDetail? Current => Volatile.Read(ref current);
    public long Revision => Current?.Revision ?? Acceptance.Revision;
    public RequestStatus Status => Current?.Status ?? Acceptance.Status;

    /// <summary>Request server cancellation explicitly. The returned state may still be nonterminal.</summary>
    public async Task<RequestDetail> CancelAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposal != null, this);
        }
        return Observe(await client.CancelRequestAsync(RequestId, cancellationToken).ConfigureAwait(false));
    }

    private RequestDetail Observe(RequestDetail detail)
    {
        lock (gate)
        {
            if (detail.Revision == Revision && detail.Status != Status)
            {
                throw new MoavConnectionException("Conflicting statuses at the same request revision.");
            }
            if (Current?.Outcome is null && detail.Revision >= Revision && (Current is null || detail.Revision > Revision))
            {
                Volatile.Write(ref current, detail);
            }
            return Current ?? detail;
        }
    }

    private async Task<RequestWatch?> TryWatchAsync(CancellationToken token)
    {
        if (client.Status == ConnectionStatus.Connected && !CommunicationClient.IsTerminal(Status))
        {
            try
            {
                return await client.WatchRequestsAsync(requestIds: [RequestId], cancellationToken: token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is MoavException or InvalidOperationException or OperationCanceledException)
            {
                // A failed or racing registration must not strand accepted work.
            }
        }
        return null;
    }

    private async Task WaitForChangeAsync(RequestWatch? watch, CancellationToken token)
    {
        var interval = TimeSpan.FromMilliseconds(500);
        if (watch == null || watch.Updates.Completion.IsCompleted)
        {
            await Task.Delay(interval, time, token).ConfigureAwait(false);
            return;
        }

        using var timer = new CancellationTokenSource(interval, time);
        using var next = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, token);
        try
        {
            while (await watch.Updates.WaitToReadAsync(next.Token).ConfigureAwait(false))
            {
                while (watch.Updates.TryRead(out var update))
                {
                    if (update.RequiresRefresh || (update.Change is { } change && change.RequestId == RequestId && change.Revision > Revision))
                    {
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // Periodic REST reconciliation also covers a silently missed final notification.
        }
        catch (MoavException)
        {
            // The watch ended. Continue via REST.
        }
    }

    /// <summary>
    /// Register before reading to cover completion on either side of the acknowledgement. Only REST advances state.
    /// Concurrent waits share terminal detail. Cancelling a wait leaves the handle reusable.
    /// </summary>
    public async Task<RequestDetail> WaitAsync(CancellationToken cancellationToken = default)
    {
        CancellationToken local;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposal != null, this);
            local = closed.Token;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime, local);
        var token = stop.Token;
        await waiting.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Current is { Outcome: not null } completed)
            {
                return completed;
            }
            await using var watch = await TryWatchAsync(token).ConfigureAwait(false);
            while (Current?.Outcome is null)
            {
                Observe(await client.GetRequestAsync(RequestId, token).ConfigureAwait(false));
                if (Current?.Outcome is null)
                {
                    await WaitForChangeAsync(watch, token).ConfigureAwait(false);
                }
            }
            return Current;
        }
        finally
        {
            waiting.Release();
        }
    }
}
