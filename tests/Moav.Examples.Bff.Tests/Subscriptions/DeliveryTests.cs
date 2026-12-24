using Moav.Client;
using Moav.Contracts.History;
using Moav.Contracts.Subscriptions;
using Moav.Examples.Bff.Subscriptions;
using Moav.Examples.Bff.Tests.Fakes;

namespace Moav.Examples.Bff.Tests.Subscriptions;

public sealed class DeliveryTests
{
    [Fact]
    public async Task Blocked_consumer_is_closed_at_capacity_while_the_healthy_one_continues_in_order()
    {
        await using var harness = new Harness(capacity: 4);
        var (healthy, upstream) = await harness.Open();
        var blocked = await harness.Acquire();
        var seen = new List<string>((await healthy.Take(1)).Describe());
        for (var sequence = 1; sequence <= 10; sequence++)
        {
            upstream.Send(sequence);
            seen.AddRange((await healthy.Take(1)).Describe());
        }

        Assert.Equal(["Snapshot", "b1", "b2", "b3", "b4", "b5", "b6", "b7", "b8", "b9", "b10"], seen);
        Assert.IsType<SharedSubscriptionOverflowException>(blocked.Failure);

        // The queued prefix stays readable, in order; then the closure is reported.
        var prefix = new List<SharedEvent<SignalSnapshot, SignalBatch>>();
        await Assert.ThrowsAsync<SharedSubscriptionOverflowException>(async () =>
        {
            await foreach (var item in blocked.ReadAllAsync(TestContext.Current.CancellationToken))
            {
                prefix.Add(item);
            }
        });
        Assert.Equal(["Snapshot", "b1", "b2", "b3"], prefix.Describe());
        Assert.Equal(1, harness.Manager.LeaseCount);
        await blocked.DisposeAsync();
        Assert.Equal(0, upstream.Disposals);
    }

    [Fact]
    public async Task Overflow_of_the_only_consumer_releases_the_upstream()
    {
        await using var harness = new Harness(capacity: 2);
        var (lease, upstream) = await harness.Open();
        upstream.Send(1);
        upstream.Send(2);

        await Wait.UntilAsync(() => harness.Manager.EntryCount == 0);

        Assert.Equal(1, upstream.Disposals);
        await lease.DisposeAsync();
        Assert.Equal(0, harness.Manager.QueuedEventCount);
    }

    [Fact]
    public async Task Late_consumer_receives_the_snapshot_and_every_batch_after_it()
    {
        await using var harness = new Harness();
        var (first, upstream) = await harness.Open();
        upstream.Send(1);
        upstream.Send(2);
        await first.Take(3);

        var late = await harness.Acquire();
        upstream.Send(3);

        Assert.Equal(["Snapshot", "b1", "b2", "b3"], (await late.Take(4)).Describe());
        Assert.Equal(1, harness.Fake.SubscribeCount);
    }

    [Fact]
    public async Task Late_consumer_past_the_replay_window_gets_an_independent_upstream_that_later_ones_share()
    {
        await using var harness = new Harness(capacity: 4);
        var (first, upstream) = await harness.Open();
        await first.Take(1);
        for (var sequence = 1; sequence <= 3; sequence++)
        {
            upstream.Send(sequence);
            await first.Take(1);
        }

        var (late, independent) = await harness.Open();
        var later = await harness.Acquire();

        Assert.NotEqual(first.UpstreamSubscriptionId, late.UpstreamSubscriptionId);
        Assert.Equal(late.UpstreamSubscriptionId, later.UpstreamSubscriptionId);
        Assert.Equal(2, harness.Manager.EntryCount);
        Assert.Equal(["Snapshot"], (await late.Take(1)).Describe());

        await first.DisposeAsync();
        Assert.Equal(1, upstream.Disposals);
        Assert.Equal(0, independent.Disposals);
    }

    [Fact]
    public async Task Live_only_late_consumer_always_joins_and_starts_at_the_join_point()
    {
        var options = new SignalSubscriptionOptions { IncludeSnapshot = false };
        await using var harness = new Harness(capacity: 4);
        var (first, upstream) = await harness.Open(options);
        for (var sequence = 1; sequence <= 5; sequence++)
        {
            upstream.Send(sequence);
            await first.Take(1);
        }

        var late = await harness.Acquire(options);
        upstream.Send(6);

        Assert.Equal(["b6"], (await late.Take(1)).Describe());
        Assert.Equal(1, harness.Fake.SubscribeCount);
    }

    [Fact]
    public async Task Recovery_discloses_interruption_and_a_new_boundary_before_later_batches()
    {
        await using var harness = new Harness();
        var (lease, upstream) = await harness.Open();
        upstream.Send(1);
        await lease.Take(2);

        upstream.SetStatus(SubscriptionStatus.Interrupted);
        Assert.Equal(["Interrupted"], (await lease.Take(1)).Describe());
        upstream.Restore();
        upstream.Send(1);

        var events = await lease.Take(2);
        Assert.Equal(["Resumed", "b1"], events.Describe());
        Assert.Equal(2, events[0].Snapshot!.Generation);

        var late = await harness.Acquire();
        var replay = await late.Take(2);
        Assert.Equal(["Snapshot", "b1"], replay.Describe());
        Assert.Equal(2, replay[0].Snapshot!.Generation);
        Assert.Equal(1, harness.Fake.SubscribeCount);
    }

    [Fact]
    public async Task Consumer_arriving_during_an_outage_does_not_receive_the_stale_snapshot()
    {
        await using var harness = new Harness();
        var (first, upstream) = await harness.Open();
        upstream.SetStatus(SubscriptionStatus.Interrupted);

        var (late, _) = await harness.Open();

        Assert.NotEqual(first.UpstreamSubscriptionId, late.UpstreamSubscriptionId);
    }

    [Fact]
    public async Task Backfill_outcome_is_forwarded_and_restored_history_is_not_replayed_to_newcomers()
    {
        var options = new SignalSubscriptionOptions { Recovery = new(RecoveryMode.HistoricalBackfill, TimeSpan.FromMinutes(1)) };
        await using var harness = new Harness();
        var (lease, upstream) = await harness.Open(options);
        await lease.Take(1);
        upstream.SetStatus(SubscriptionStatus.Interrupted);
        await lease.Take(1);
        upstream.SetStatus(SubscriptionStatus.Recovering);
        upstream.Restore();
        Assert.Equal(["Resumed"], (await lease.Take(1)).Describe());

        var outcome = new RecoveryOutcome(new HistoryPosition("lineage", "9"), false, false, "Recovery window exceeded");
        upstream.CompleteRecovery(outcome);

        var events = await lease.Take(1);
        Assert.Equal(SharedEventKind.RecoveryCompleted, events[0].Kind);
        Assert.Same(outcome, events[0].Recovery);
        var (late, _) = await harness.Open(options);
        Assert.NotEqual(lease.UpstreamSubscriptionId, late.UpstreamSubscriptionId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Upstream_end_reaches_every_consumer_and_the_next_acquisition_starts_over(bool fault)
    {
        await using var harness = new Harness();
        var (first, upstream) = await harness.Open();
        var second = await harness.Acquire();
        upstream.Send(1);
        var failure = new MoavSubscriptionException("upstream-1", MoavSubscriptionException.DeliveryGapCode, "synthetic gap");
        if (fault)
        {
            upstream.Fail(failure);
        }
        else
        {
            upstream.Close();
        }

        foreach (var lease in new[] { first, second })
        {
            Assert.Equal(["Snapshot", "b1"], (await lease.Take(2)).Describe());
            var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => lease.Take(1));
            Assert.Equal(fault ? MoavSubscriptionException.DeliveryGapCode : MoavSubscriptionException.ClosedCode, error.Code);
        }

        await Wait.UntilAsync(() => harness.Manager.EntryCount == 0);
        Assert.Equal(1, upstream.Disposals);
        await harness.Open();
        Assert.Equal(2, harness.Fake.SubscribeCount);
    }

    [Fact]
    public async Task Drops_the_SDK_already_discloses_keep_the_subscription_open()
    {
        // Under the Fault policy only a backfill counts drops, and its outcome reports them.
        await using var harness = new Harness();
        var (lease, upstream) = await harness.Open();
        upstream.DroppedBatches = 1;
        upstream.Send(1);

        Assert.Equal(["Snapshot", "b1"], (await lease.Take(2)).Describe());
    }

    [Fact]
    public async Task Reconnect_in_progress_right_after_subscribing_does_not_fail_the_acquisition()
    {
        var options = new SignalSubscriptionOptions { IncludeSnapshot = false };
        await using var harness = new Harness();
        var acquiring = harness.Acquire(options);
        var call = await harness.Fake.NextCallAsync();
        var upstream = call.Signals(snapshot: false, acknowledged: false);
        var lease = await acquiring;

        upstream.SetStatus(SubscriptionStatus.Interrupted);
        Assert.Equal(["Interrupted"], (await lease.Take(1)).Describe());
        upstream.Restore(snapshot: false);

        Assert.Equal(["Resumed"], (await lease.Take(1)).Describe());
    }

    [Fact]
    public async Task Silent_upstream_drops_close_the_shared_report_subscription()
    {
        await using var harness = new Harness();
        var acquiring = harness.Manager.AcquireReportsAsync(
            new SubscribeReportsRequest(string.Empty, [new("example.source", null, "example.report")]),
            cancellationToken: TestContext.Current.CancellationToken);
        var upstream = (await harness.Fake.NextCallAsync()).Reports(SubscriptionOverflowPolicy.DropOldest);
        var lease = await acquiring;
        await lease.Take(1);
        upstream.DroppedBatches = 1;
        upstream.Send(2);

        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => lease.Take(1));

        Assert.Equal(MoavSubscriptionException.BufferOverflowCode, error.Code);
    }
}
