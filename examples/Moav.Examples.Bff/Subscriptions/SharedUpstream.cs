using System.Diagnostics.CodeAnalysis;
using Moav.Client;

namespace Moav.Examples.Bff.Subscriptions;

/// <summary>One manager entry: an upstream subscription, the task that pumps it and the leases it feeds.</summary>
internal abstract class SharedUpstream
{
    public Task Run { get; protected set; } = Task.CompletedTask;

    public abstract int LeaseCount { get; }

    public abstract int QueuedCount { get; }

    /// <summary>Shutdown, under the manager lock: close every lease. The caller then calls <see cref="Stop"/>.</summary>
    public abstract void Shutdown(Exception pending);

    public abstract void Stop();
}

/// <summary>
/// All state shared with callers is guarded by the manager lock. <see cref="RunAsync"/> is the only owner of the upstream
/// handle, so it is disposed exactly once; releasing the last lease just cancels that task.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The token source has no timer, link or wait handle, and a late Stop must stay valid.")]
internal sealed class SharedUpstream<TSnapshot, TBatch> : SharedUpstream
    where TSnapshot : class
    where TBatch : class
{
    private readonly SharedSubscriptionManager manager;
    private readonly SharingKey key;
    private readonly List<SharedSubscription<TSnapshot, TBatch>> leases = [];
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private UpstreamHandle<TSnapshot, TBatch>? handle;

    // Everything a late consumer needs to reach the current state; null once that can no longer be offered.
    private List<SharedEvent<TSnapshot, TBatch>>? replay;
    private bool retired;

    public SharedUpstream(SharedSubscriptionManager manager, SharingKey key)
    {
        this.manager = manager;
        this.key = key;
        replay = key.IncludeSnapshot ? [] : null;
        _ = ready.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public Task Ready => ready.Task;

    public string SubscriptionId => handle?.SubscriptionId ?? string.Empty;

    public SubscriptionStatus Status => handle?.Status ?? SubscriptionStatus.Pending;

    public override int LeaseCount => leases.Count;

    public override int QueuedCount => leases.Sum(lease => lease.Queued) + (replay?.Count ?? 0);

    /// <summary>
    /// Whether a new consumer can join. Without a snapshot it starts at the join point. With one it needs the boundary and
    /// everything after it; otherwise it gets its own upstream. Under the manager lock.
    /// </summary>
    public bool Joinable =>
        !retired && (handle is null
            || handle.Status is not (SubscriptionStatus.Closed or SubscriptionStatus.Faulted)
                && (!key.IncludeSnapshot || replay is not null && handle.Status == SubscriptionStatus.Live));

    /// <summary>Under the manager lock.</summary>
    public SharedSubscription<TSnapshot, TBatch> Join(int capacity)
    {
        var lease = new SharedSubscription<TSnapshot, TBatch>(this, capacity);
        foreach (var item in replay ?? [])
        {
            lease.TryWrite(item);
        }

        leases.Add(lease);
        return lease;
    }

    public void Start(Func<CancellationToken, Task<UpstreamHandle<TSnapshot, TBatch>>> subscribe) =>
        Run = Task.Run(() => RunAsync(subscribe), CancellationToken.None);

    public override void Stop() => stop.Cancel();

    public Task LeaveAsync(SharedSubscription<TSnapshot, TBatch> lease)
    {
        bool last;
        bool release = false;
        lock (manager.Gate)
        {
            leases.Remove(lease);
            lease.Close();
            last = leases.Count == 0;
            if (last && !retired)
            {
                Retire();
                release = true;
            }
        }

        if (release)
        {
            Stop();
        }

        return last ? Run : Task.CompletedTask;
    }

    public override void Shutdown(Exception pending)
    {
        Retire();
        foreach (var lease in leases)
        {
            lease.Close();
        }

        leases.Clear();
        ready.TrySetException(pending);
    }

    private void Retire()
    {
        retired = true;
        replay = null;
        manager.Forget(key, this);
    }

    private void Fault(Exception error)
    {
        lock (manager.Gate)
        {
            if (retired)
            {
                return;
            }

            // Removed from the map before any waiter observes the failure, so a retry starts afresh.
            Retire();
            foreach (var lease in leases)
            {
                lease.Fail(error);
            }

            leases.Clear();
            ready.TrySetException(error);
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task<UpstreamHandle<TSnapshot, TBatch>>> subscribe)
    {
        UpstreamHandle<TSnapshot, TBatch>? subscribed = null;
        try
        {
            subscribed = await subscribe(stop.Token).ConfigureAwait(false);
            var snapshot = subscribed.Snapshot;
            // Unknown during a restore: the first restored epoch then reads as new, which it is.
            var epoch = snapshot is null ? subscribed.Acknowledged ?? default : subscribed.EpochOf(snapshot);
            lock (manager.Gate)
            {
                if (retired)
                {
                    return;
                }

                handle = subscribed;
                if (key.IncludeSnapshot && snapshot is not null)
                {
                    var initial = new SharedEvent<TSnapshot, TBatch>(SharedEventKind.Snapshot, snapshot);
                    Deliver(initial);
                    replay?.Add(initial);
                }

                ready.TrySetResult();
            }

            await PumpAsync(subscribed, epoch).ConfigureAwait(false);
            Fault(new MoavSubscriptionException(subscribed.SubscriptionId, MoavSubscriptionException.ClosedCode, "The upstream subscription was closed."));
        }
        catch (Exception error)
        {
            // After Stop the lock-guarded state is already retired, so this is a no-op then.
            Fault(error);
        }
        finally
        {
            if (subscribed is not null)
            {
                try
                {
                    await subscribed.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error) when (error is MoavException or ObjectDisposedException)
                {
                    // The SDK releases the registration with its connection.
                }
            }

            manager.Remove(this);
        }
    }

    private async Task PumpAsync(UpstreamHandle<TSnapshot, TBatch> upstream, Epoch epoch)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        upstream.Watch((_, _) => Volatile.Read(ref changed).TrySetResult());
        changed.TrySetResult();
        Epoch? previous = null;
        RecoveryOutcome? recovery = null;
        var interrupted = false;

        var batches = upstream.ReadAllAsync(stop.Token).GetAsyncEnumerator(stop.Token);
        await using var disposal = batches.ConfigureAwait(false);
        var next = batches.MoveNextAsync().AsTask();
        while (true)
        {
            // Batches come first: a status change is acted on only when none is waiting.
            if (!next.IsCompleted)
            {
                await Task.WhenAny(next, changed.Task).ConfigureAwait(false);
            }

            if (next.IsCompleted)
            {
                if (!await next.ConfigureAwait(false))
                {
                    return;
                }

                if (upstream.SilentDrops > 0)
                {
                    throw new MoavSubscriptionException(upstream.SubscriptionId, MoavSubscriptionException.BufferOverflowCode, "The upstream buffer dropped batches.");
                }

                var batch = batches.Current;
                var of = upstream.EpochOf(batch);
                if (of != epoch && of != previous)
                {
                    Resume(of);
                }

                Publish(new(SharedEventKind.Batch, Batch: batch));
                next = batches.MoveNextAsync().AsTask();
                continue;
            }

            Volatile.Write(ref changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            var status = upstream.Status;
            if (status == SubscriptionStatus.Interrupted && !interrupted)
            {
                interrupted = true;
                Publish(new(SharedEventKind.Interrupted), static _ => null);
            }
            else if (status == SubscriptionStatus.Live && upstream.Acknowledged is { } current && current != epoch)
            {
                // Without an acknowledgement it was interrupted again since the read; another change follows.
                Resume(current);
            }

            if (upstream.LastRecovery is { } outcome && !ReferenceEquals(outcome, recovery))
            {
                recovery = outcome;
                Publish(new(SharedEventKind.RecoveryCompleted, Recovery: outcome));
            }
        }

        void Resume(Epoch restored)
        {
            previous = epoch;
            epoch = restored;
            interrupted = false;
            var snapshot = upstream.Snapshot is { } current && upstream.EpochOf(current) == restored ? current : null;

            // Recovered history follows a backfill restore and is not current state, so newcomers are not replayed it.
            Publish(
                new(SharedEventKind.Resumed, snapshot),
                _ => snapshot is null || key.Recovery == RecoveryMode.HistoricalBackfill || !key.IncludeSnapshot
                    ? null
                    : [new(SharedEventKind.Snapshot, snapshot)]);
        }
    }

    /// <summary>Delivers to every lease and updates the replay, atomically with joins and releases.</summary>
    private void Publish(
        SharedEvent<TSnapshot, TBatch> item,
        Func<List<SharedEvent<TSnapshot, TBatch>>?, List<SharedEvent<TSnapshot, TBatch>>?>? updateReplay = null)
    {
        var release = false;
        lock (manager.Gate)
        {
            if (retired)
            {
                return;
            }

            Deliver(item);
            if (updateReplay is not null)
            {
                replay = updateReplay(replay);
            }
            else if (replay is not null && item.Kind == SharedEventKind.Batch)
            {
                if (replay.Count < manager.ReplayCapacity)
                {
                    replay.Add(item);
                }
                else
                {
                    replay = null;
                }
            }

            if (leases.Count == 0)
            {
                Retire();
                release = true;
            }
        }

        if (release)
        {
            Stop();
        }
    }

    private void Deliver(SharedEvent<TSnapshot, TBatch> item)
    {
        for (var index = leases.Count - 1; index >= 0; index--)
        {
            if (!leases[index].TryWrite(item))
            {
                leases[index].Fail(new SharedSubscriptionOverflowException(manager.QueueCapacity));
                leases.RemoveAt(index);
            }
        }
    }
}
