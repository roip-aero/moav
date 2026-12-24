using System.Collections.Concurrent;
using Moav.Examples.Bff.Tests.Fakes;

namespace Moav.Examples.Bff.Tests.Subscriptions;

public sealed class LifecycleTests
{
    [Fact]
    public async Task Releasing_one_lease_keeps_the_other_and_the_last_release_unsubscribes_once()
    {
        await using var harness = new Harness();
        var (first, upstream) = await harness.Open();
        var second = await harness.Acquire();

        await first.DisposeAsync();
        await first.DisposeAsync();
        upstream.Send(1);

        Assert.Equal(0, upstream.Disposals);
        Assert.Equal(["Snapshot", "b1"], (await second.Take(2)).Describe());
        Assert.Empty(await Drain(first));

        upstream.Send(2);
        await Task.WhenAll(second.DisposeAsync().AsTask(), second.DisposeAsync().AsTask());
        await second.DisposeAsync();

        Assert.Equal(1, upstream.Disposals);
        AssertEmpty(harness);
    }

    [Fact]
    public async Task Cancelling_one_waiter_leaves_the_shared_acquisition_running()
    {
        await using var harness = new Harness();
        using var cancel = new CancellationTokenSource();
        var cancelled = harness.AcquireWith(cancel.Token);
        var kept = harness.Acquire();
        var call = await harness.Fake.NextCallAsync();

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(call.Token.IsCancellationRequested);
        call.Signals();

        await using var lease = await kept;
        Assert.Equal(1, harness.Manager.LeaseCount);
    }

    [Fact]
    public async Task Cancelling_every_waiter_cancels_the_upstream_call_and_leaves_nothing()
    {
        await using var harness = new Harness();
        using var cancel = new CancellationTokenSource();
        var acquiring = harness.AcquireWith(cancel.Token);
        var call = await harness.Fake.NextCallAsync();

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquiring);
        await Wait.UntilAsync(() => call.Token.IsCancellationRequested && harness.Manager.EntryCount == 0);
        AssertEmpty(harness);
        await harness.Open();
        Assert.Equal(2, harness.Fake.SubscribeCount);
    }

    [Fact]
    public async Task Already_cancelled_acquisition_does_not_subscribe()
    {
        await using var harness = new Harness();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.AcquireWith(new CancellationToken(true)));

        Assert.Equal(0, harness.Fake.SubscribeCount);
    }

    [Fact]
    public async Task Reacquiring_while_the_last_release_is_in_flight_creates_a_new_upstream()
    {
        await using var harness = new Harness();
        var (first, old) = await harness.Open();
        old.ReleaseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasing = first.DisposeAsync().AsTask();
        await Wait.UntilAsync(() => old.Disposals == 1);

        var (second, fresh) = await harness.Open();

        Assert.False(releasing.IsCompleted);
        Assert.NotEqual(first.UpstreamSubscriptionId, second.UpstreamSubscriptionId);
        old.ReleaseGate.SetResult();
        await releasing;
        Assert.Equal(1, harness.Manager.EntryCount);
        Assert.Equal(0, fresh.Disposals);
    }

    [Fact]
    public async Task Simultaneous_release_and_reacquisition_never_strands_or_double_releases_an_upstream()
    {
        await using var harness = new Harness();
        var upstreams = new ConcurrentBag<FakeSignalSubscription>();
        harness.Fake.Responder = call =>
        {
            if (call.TrySignals() is { } upstream)
            {
                upstreams.Add(upstream);
            }
        };

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (var round = 0; round < 50; round++)
            {
                var lease = await harness.Acquire().WaitAsync(Wait.Limit);
                Assert.Null(lease.Failure);
                await lease.DisposeAsync();
            }
        })));

        AssertEmpty(harness);
        Assert.All(upstreams, upstream => Assert.Equal(1, upstream.Disposals));
        Assert.Equal(harness.Fake.SubscribeCount, upstreams.Count);
    }

    [Fact]
    public async Task Shutdown_releases_every_upstream_once_and_stops_pending_acquisitions()
    {
        var harness = new Harness();
        var (live, upstream) = await harness.Open();
        upstream.Send(1);
        var pending = harness.Acquire(null, Harness.Mode);
        var call = await harness.Fake.NextCallAsync();

        await Task.WhenAll(harness.Manager.DisposeAsync().AsTask(), harness.Manager.DisposeAsync().AsTask());
        await harness.Manager.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => harness.Acquire());
        Assert.True(call.Token.IsCancellationRequested);
        Assert.Equal(1, upstream.Disposals);
        Assert.Empty(await Drain(live));
        AssertEmpty(harness);
        await live.DisposeAsync();
    }

    private static void AssertEmpty(Harness harness)
    {
        Assert.Equal(0, harness.Manager.EntryCount);
        Assert.Equal(0, harness.Manager.LeaseCount);
        Assert.Equal(0, harness.Manager.QueuedEventCount);
    }

    private static async Task<List<string>> Drain(
        Bff.Subscriptions.SharedSubscription<Client.SignalSnapshot, Contracts.Subscriptions.SignalBatch> lease)
    {
        var events = new List<string>();
        using var deadline = new CancellationTokenSource(Wait.Limit);
        await foreach (var item in lease.ReadAllAsync(deadline.Token))
        {
            events.Add(item.Kind.ToString());
        }

        return events;
    }
}
