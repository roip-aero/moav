using Moav.Client;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;
using Moav.Examples.Bff.Tests.Fakes;

namespace Moav.Examples.Bff.Tests.Subscriptions;

public sealed class SharingTests
{
    [Fact]
    public async Task Concurrent_equivalent_acquisitions_share_one_upstream_with_independent_leases()
    {
        await using var harness = new Harness();
        var first = harness.Acquire(null, Harness.Speed, Harness.Mode);
        var second = harness.Acquire(null, Harness.Mode, Harness.Speed, Harness.Mode);
        var call = await harness.Fake.NextCallAsync();
        var upstream = call.Signals();

        await using var a = await first;
        await using var b = await second;

        Assert.NotSame(a, b);
        Assert.Equal(1, harness.Fake.SubscribeCount);
        Assert.Equal(1, harness.Manager.EntryCount);
        Assert.Equal(2, harness.Manager.LeaseCount);
        Assert.Equal(a.UpstreamSubscriptionId, b.UpstreamSubscriptionId);
        Assert.Equal([Harness.Mode, Harness.Speed], (IReadOnlyList<StreamKey>)call.Request);
        var options = (SignalSubscriptionOptions)call.Options!;
        Assert.Equal(SubscriptionOverflowPolicy.Fault, options.OverflowPolicy);

        upstream.Send(1);
        Assert.Equal(["Snapshot", "b1"], (await a.Take(2)).Describe());
        Assert.Equal(["Snapshot", "b1"], (await b.Take(2)).Describe());
    }

    public static TheoryData<string> Dimensions =>
        ["entity", "provider", "signal", "extraStream", "delivery", "interval", "quality", "snapshot", "recoveryMode", "duration", "recoveryBuffer", "checkpoint"];

    [Theory]
    [MemberData(nameof(Dimensions))]
    public async Task Every_sharing_key_dimension_separates_upstreams(string dimension)
    {
        await using var harness = new Harness();
        var options = new SignalSubscriptionOptions
        {
            IntervalMs = 100,
            Recovery = new(RecoveryMode.HistoricalBackfill, TimeSpan.FromMinutes(1), 100, new HistoryPosition("lineage", "1")),
        };
        StreamKey[] streams = [Harness.Speed];
        var (first, _) = await harness.Open(options);

        var changed = dimension switch
        {
            "delivery" => options with { Delivery = DeliveryMode.OnChange },
            "interval" => options with { IntervalMs = 200 },
            "quality" => options with { QualityPolicy = QualityPolicy.ValidMeasurements },
            "snapshot" => options with { IncludeSnapshot = false },
            "recoveryMode" => options with { Recovery = options.Recovery with { Mode = RecoveryMode.Snapshot } },
            "duration" => options with { Recovery = options.Recovery with { Duration = TimeSpan.FromMinutes(2) } },
            "recoveryBuffer" => options with { Recovery = options.Recovery with { BufferCapacity = 101 } },
            "checkpoint" => options with { Recovery = options.Recovery with { Checkpoint = new("lineage", "2") } },
            _ => options,
        };
        streams = dimension switch
        {
            "entity" => [Harness.Speed with { EntityId = null }],
            "provider" => [Harness.Speed with { ProviderId = "example.other" }],
            "signal" => [Harness.Mode],
            "extraStream" => [Harness.Speed, Harness.Mode],
            _ => streams,
        };
        var second = harness.Acquire(changed, streams);
        (await harness.Fake.NextCallAsync()).Signals(changed.IncludeSnapshot);
        var other = await second;

        Assert.Equal(2, harness.Fake.SubscribeCount);
        Assert.NotEqual(first.UpstreamSubscriptionId, other.UpstreamSubscriptionId);
    }

    [Fact]
    public async Task Signal_and_report_streams_with_equal_names_are_separate()
    {
        await using var harness = new Harness();
        await harness.Open();
        var acquiring = harness.Manager.AcquireReportsAsync(
            new SubscribeReportsRequest(string.Empty, [new ReportKey("example.source", "unit-1", "example.speed")], DeliveryMode.Latest),
            cancellationToken: TestContext.Current.CancellationToken);
        var upstream = (await harness.Fake.NextCallAsync()).Reports();
        var reports = await acquiring;
        upstream.Send(1);

        var events = await reports.Take(2);

        Assert.Equal(2, harness.Manager.EntryCount);
        Assert.NotNull(events[0].Snapshot);
        Assert.Equal(1, events[1].Batch!.BatchSequence);
    }

    [Fact]
    public async Task Equivalent_report_selections_share_independently_of_order()
    {
        await using var harness = new Harness();
        var one = new ReportKey("example.source", null, "example.one");
        var two = new ReportKey("example.source", null, "example.two");
        var first = harness.Manager.AcquireReportsAsync(new(string.Empty, [one, two]), cancellationToken: TestContext.Current.CancellationToken);
        var second = harness.Manager.AcquireReportsAsync(new(string.Empty, [two, one]), cancellationToken: TestContext.Current.CancellationToken);
        (await harness.Fake.NextCallAsync()).Reports();

        Assert.Equal((await first).UpstreamSubscriptionId, (await second).UpstreamSubscriptionId);
        Assert.Equal(1, harness.Fake.SubscribeCount);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("capacity")]
    [InlineData("overflow")]
    public async Task Settings_owned_by_the_manager_are_rejected(string setting)
    {
        await using var harness = new Harness();
        var options = setting switch
        {
            "id" => new SignalSubscriptionOptions { SubscriptionId = "mine" },
            "capacity" => new SignalSubscriptionOptions { BufferCapacity = 1 },
            _ => new SignalSubscriptionOptions { OverflowPolicy = SubscriptionOverflowPolicy.DropOldest },
        };

        await Assert.ThrowsAsync<ArgumentException>(() => harness.Acquire(options));

        Assert.Equal(0, harness.Manager.EntryCount);
    }

    [Fact]
    public async Task Failed_first_acquisition_fails_every_waiter_and_does_not_poison_the_key()
    {
        await using var harness = new Harness();
        var first = harness.Acquire();
        var second = harness.Acquire();
        var failure = new MoavConnectionException("synthetic outage");
        (await harness.Fake.NextCallAsync()).Fail(failure);

        Assert.Same(failure, await Assert.ThrowsAsync<MoavConnectionException>(() => first));
        Assert.Same(failure, await Assert.ThrowsAsync<MoavConnectionException>(() => second));
        await Wait.UntilAsync(() => harness.Manager.EntryCount == 0);
        Assert.Equal(0, harness.Manager.LeaseCount);

        var (lease, _) = await harness.Open();
        Assert.Equal(2, harness.Fake.SubscribeCount);
        Assert.Equal(["Snapshot"], (await lease.Take(1)).Describe());
    }
}
