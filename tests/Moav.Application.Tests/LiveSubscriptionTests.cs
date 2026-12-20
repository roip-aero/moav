using Moav.Application.Live;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;

namespace Moav.Application.Tests;

public class LiveSubscriptionTests
{
    private static readonly StreamKey LevelA = new(TestFixture.ProviderId, "unit-a", "a.level");
    private static readonly StreamKey LevelA2 = new(TestFixture.ProviderId, "unit-a2", "a.level");

    private static SubscribeSignalsRequest Request(string id, DeliveryMode mode = DeliveryMode.EveryObservation, params StreamKey[] streams) =>
        new(id, streams.Length == 0 ? [LevelA] : streams, mode);

    [Fact]
    public void Observation_admitted_during_snapshot_initialization_is_delivered_exactly_once()
    {
        var f = new TestFixture();
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));

        // Capture the snapshot at boundary W, then admit a new observation before the snapshot is "sent".
        var outcome = f.Live.Subscribe("c1", Request("s1"));
        f.Processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start.AddSeconds(1)));

        Assert.True(outcome.Accepted);
        var snapshot = Assert.Single(outcome.Snapshot);
        Assert.Equal(1, snapshot.Latest!.Value!.Value.GetInt32());
        Assert.True(snapshot.Latest.IngestionSequence <= outcome.BoundarySequence);

        var live = outcome.Subscription!.Drain(100);
        var delivered = Assert.Single(live.Observations);
        Assert.Equal(2, delivered.Value!.Value.GetInt32());
        Assert.True(delivered.IngestionSequence > outcome.BoundarySequence);
        Assert.Equal(0, live.Lost);
    }

    [Fact]
    public async Task Concurrent_ingestion_and_subscribe_never_lose_or_duplicate_across_the_boundary()
    {
        const int Reports = 2_000;
        var f = new TestFixture(new IngestionOptions { SubscriptionQueueCapacity = Reports * 2 });
        using var gate = new Barrier(2);

        var producer = Task.Run(() =>
        {
            gate.SignalAndWait(TestContext.Current.CancellationToken);
            for (var i = 1; i <= Reports; i++)
            {
                f.Processor.Process(TestFixture.Make("unit-a", i % 900, TestFixture.Start.AddMilliseconds(i)));
            }
        }, TestContext.Current.CancellationToken);

        var outcomes = new List<SubscribeOutcome>();
        gate.SignalAndWait(TestContext.Current.CancellationToken);
        for (var i = 0; i < 50; i++)
        {
            outcomes.Add(f.Live.Subscribe("c1", Request($"s{i}")));
            await Task.Yield();
        }

        await producer.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        foreach (var outcome in outcomes)
        {
            var seen = new List<long>();
            if (outcome.Snapshot.Single().Latest is { } fromSnapshot)
            {
                Assert.True(fromSnapshot.IngestionSequence <= outcome.BoundarySequence);
                seen.Add(fromSnapshot.IngestionSequence);
            }

            var live = outcome.Subscription!.Drain(int.MaxValue);
            Assert.Equal(0, live.Lost);
            Assert.All(live.Observations, o => Assert.True(o.IngestionSequence > outcome.BoundarySequence));
            seen.AddRange(live.Observations.Select(o => o.IngestionSequence));

            // Every report after the boundary arrives exactly once and in order; the snapshot covers everything up to it.
            Assert.Equal(seen.Distinct().Count(), seen.Count);
            Assert.Equal(seen.Order().ToList(), seen);
            Assert.Equal(Reports - outcome.BoundarySequence, live.Observations.Count);
        }
    }

    [Fact]
    public void Invalid_selection_is_rejected_atomically_with_reasons_per_stream()
    {
        var f = new TestFixture();
        var unknown = new StreamKey(TestFixture.ProviderId, "unit-a", "a.nothing");
        var ambiguous = new StreamKey(TestFixture.ProviderId, null, "a.level");

        var outcome = f.Live.Subscribe("c1", Request("s1", DeliveryMode.EveryObservation, LevelA, unknown, ambiguous));

        Assert.False(outcome.Accepted);
        Assert.Null(outcome.Subscription);
        Assert.Equal(2, outcome.Rejections.Count);
        Assert.Contains(outcome.Rejections, r => r.Stream == unknown && r.Code == "UNKNOWN_STREAM");
        Assert.Contains(outcome.Rejections, r => r.Stream == ambiguous && r.Code == "AMBIGUOUS_TARGET");
        Assert.Equal(0, f.Live.SubscriptionCount);
        Assert.Equal(0, f.Live.InterestedStreamCount);
    }

    [Fact]
    public void Duplicate_subscription_ids_empty_and_oversized_requests_are_rejected()
    {
        var f = new TestFixture(new IngestionOptions { MaxSignalStreamsPerSubscription = 1 });
        Assert.True(f.Live.Subscribe("c1", Request("s1")).Accepted);
        Assert.Equal("DUPLICATE_SUBSCRIPTION", f.Live.Subscribe("c1", Request("s1")).RejectionCode);
        Assert.True(f.Live.Subscribe("c2", Request("s1")).Accepted, "subscription IDs are connection-scoped");
        Assert.Equal("LIMIT_EXCEEDED", f.Live.Subscribe("c1", Request("s2", DeliveryMode.EveryObservation, LevelA, LevelA2)).RejectionCode);
        Assert.Equal("VALIDATION_FAILED", f.Live.Subscribe("c1", new SubscribeSignalsRequest("s3", [])).RejectionCode);
        Assert.Equal(2, f.Live.SubscriptionCount);
    }

    [Fact]
    public void Unsubscribe_and_connection_removal_release_every_registration()
    {
        var f = new TestFixture();
        var s1 = f.Live.Subscribe("c1", Request("s1", DeliveryMode.EveryObservation, LevelA, LevelA2)).Subscription!;
        f.Live.Subscribe("c1", Request("s2"));
        f.Live.Subscribe("c2", Request("s1"));
        Assert.Equal(3, f.Live.SubscriptionCount);

        Assert.True(f.Live.Unsubscribe("c1", "s1"));
        Assert.False(f.Live.Unsubscribe("c1", "s1"));
        Assert.True(s1.IsClosed);
        Assert.Equal(2, f.Live.RemoveConnection("c1") + f.Live.RemoveConnection("c2"));

        Assert.Equal(0, f.Live.SubscriptionCount);
        Assert.Equal(0, f.Live.InterestedStreamCount);
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        Assert.Empty(s1.Drain(10).Observations);
    }

    [Fact]
    public async Task Closed_subscription_stops_waiters()
    {
        var f = new TestFixture();
        var subscription = f.Live.Subscribe("c1", Request("s1")).Subscription!;
        var wait = subscription.WaitAsync(TestContext.Current.CancellationToken).AsTask();
        f.Live.RemoveConnection("c1");
        Assert.False(await wait.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Latest_mode_coalesces_per_stream_without_counting_loss()
    {
        var f = new TestFixture();
        var subscription = f.Live.Subscribe("c1", Request("s1", DeliveryMode.Latest, LevelA, LevelA2)).Subscription!;
        for (var i = 1; i <= 5; i++)
        {
            f.Processor.Process(TestFixture.Make("unit-a", i, TestFixture.Start.AddSeconds(i)));
        }

        f.Processor.Process(TestFixture.Make("unit-a2", 9, TestFixture.Start));
        var batch = subscription.Drain(100);
        Assert.Equal(0, batch.Lost);
        Assert.Equal(2, batch.Observations.Count);
        Assert.Equal(5, batch.Observations.Single(o => o.EntityId == "unit-a").Value!.Value.GetInt32());
    }

    [Fact]
    public void Every_observation_queue_overflow_drops_oldest_and_reports_the_gap()
    {
        var f = new TestFixture(new IngestionOptions { SubscriptionQueueCapacity = 3 });
        var subscription = f.Live.Subscribe("c1", Request("s1")).Subscription!;
        for (var i = 1; i <= 5; i++)
        {
            f.Processor.Process(TestFixture.Make("unit-a", i, TestFixture.Start.AddSeconds(i)));
        }

        var batch = subscription.Drain(100);
        Assert.Equal(2, batch.Lost);
        Assert.Equal([3, 4, 5], batch.Observations.Select(o => o.Value!.Value.GetInt32()));
        Assert.Equal(0, subscription.Drain(100).Lost);
    }

    [Fact]
    public void Valid_measurement_policy_filters_duplicates_and_nulls()
    {
        var f = new TestFixture();
        var x = new StreamKey(TestFixture.ProviderId, "unit-a", "a.reading-x");
        var subscription = f.Live.Subscribe("c1", new SubscribeSignalsRequest("s1", [x], DeliveryMode.EveryObservation, QualityPolicy: QualityPolicy.ValidMeasurements)).Subscription!;
        var report = TestFixture.Make("unit-a", 1, TestFixture.Start, "o1", x: 1.5);
        f.Processor.Process(report);
        f.Processor.Process(report);
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start.AddSeconds(1), "o2", x: null));

        var delivered = Assert.Single(subscription.Drain(100).Observations);
        Assert.Equal(1.5, delivered.Value!.Value.GetDouble());
    }

    [Fact]
    public void Query_returns_never_received_streams_with_evaluation_time()
    {
        var f = new TestFixture();
        CurrentSignalState state = f.Live.Query([LevelA2]).Single();
        Assert.Null(state.Latest);
        Assert.Equal(Contracts.Quality.Freshness.NeverReceived, state.Freshness);
        Assert.Equal(TestFixture.Start, state.EvaluatedAt);
    }
}
