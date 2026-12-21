using Moav.Application.Live;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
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
        Assert.Equal("VALIDATION_FAILED", outcome.RejectionCode);
        Assert.Equal(0, f.Live.SubscriptionCount);
        Assert.Equal(0, f.Live.InterestedStreamCount);
    }

    [Fact]
    public void Common_per_stream_rejection_code_becomes_the_request_code()
    {
        var f = new TestFixture();
        var outcome = f.Live.Subscribe("c1", Request("s1", DeliveryMode.EveryObservation,
            new StreamKey(TestFixture.ProviderId, null, "a.level"), new StreamKey(TestFixture.ProviderId, null, "a.phase")));
        Assert.Equal("AMBIGUOUS_TARGET", outcome.RejectionCode);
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

    [Fact]
    public void Snapshot_race_is_resolved_at_the_boundary_deterministically()
    {
        var f = new TestFixture();
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));

        using var captureEntered = new ManualResetEventSlim();
        using var releaseCapture = new ManualResetEventSlim();
        using var producerAtGate = new ManualResetEventSlim();
        f.Live.CaptureHookForTests = () =>
        {
            captureEntered.Set();
            releaseCapture.Wait(TimeSpan.FromSeconds(10));
        };
        f.Live.CommitHookForTests = producerAtGate.Set;

        SubscribeOutcome? outcome = null;
        Exception? failure = null;
        var subscriber = new Thread(() => Guard(() => outcome = f.Live.Subscribe("c1", Request("s1")), ref failure));
        subscriber.Start();
        Assert.True(captureEntered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), "capture did not start");

        // Capture is paused inside the gate. The producer's commit now has to wait for the gate.
        var producer = new Thread(() => Guard(() => f.Processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start.AddSeconds(1))), ref failure));
        producer.Start();
        Assert.True(producerAtGate.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken), "producer did not reach the gate");
        SpinWait.SpinUntil(() => (producer.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(2));
        Assert.True(producer.IsAlive, "the producer must not pass the gate while capture holds it");

        releaseCapture.Set();
        Assert.True(subscriber.Join(TimeSpan.FromSeconds(10)));
        Assert.True(producer.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(failure);

        Assert.NotNull(outcome);
        Assert.True(outcome.Accepted);
        Assert.Equal(1, outcome.BoundarySequence);
        var snapshot = Assert.Single(outcome.Snapshot);
        Assert.Equal(1, snapshot.Latest!.Value!.Value.GetInt32());

        var live = outcome.Subscription!.Drain(100);
        Assert.Equal(0, live.Lost);
        var injected = Assert.Single(live.Observations);
        Assert.Equal(2, injected.Value!.Value.GetInt32());
        Assert.True(injected.IngestionSequence > outcome.BoundarySequence);

        Assert.True(f.Live.Unsubscribe("c1", "s1"));
        Assert.Equal(0, f.Live.SubscriptionCount);
        Assert.Equal(0, f.Live.InterestedStreamCount);
    }

    private static void Guard(Action action, ref Exception? failure)
    {
        try
        {
            action();
        }
#pragma warning disable CA1031 // Failures on helper threads are reported by the test instead of crashing the process.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failure = ex;
        }
    }

    [Fact]
    public void Latest_mode_ignores_late_and_duplicate_arrivals_before_draining()
    {
        var f = new TestFixture();
        var subscription = f.Live.Subscribe("c1", Request("s1", DeliveryMode.Latest)).Subscription!;
        var current = TestFixture.Make("unit-a", 10, TestFixture.Start.AddSeconds(5), "o1");
        f.Processor.Process(current);
        f.Processor.Process(TestFixture.Make("unit-a", 3, TestFixture.Start, "o2"));
        f.Processor.Process(current);

        var batch = subscription.Drain(100);
        var delivered = Assert.Single(batch.Observations);
        Assert.Equal(10, delivered.Value!.Value.GetInt32());
        Assert.Equal(ObservationFlags.None, delivered.Flags);
        Assert.Equal(0, batch.Lost);

        f.Processor.Process(TestFixture.Make("unit-a", 4, TestFixture.Start.AddSeconds(1), "o3"));
        f.Processor.Process(current);
        Assert.Empty(subscription.Drain(100).Observations);
    }

    [Fact]
    public void Every_observation_mode_routes_late_and_duplicate_occurrences()
    {
        var f = new TestFixture();
        var subscription = f.Live.Subscribe("c1", Request("s1")).Subscription!;
        var current = TestFixture.Make("unit-a", 10, TestFixture.Start.AddSeconds(5), "o1");
        f.Processor.Process(current);
        f.Processor.Process(TestFixture.Make("unit-a", 3, TestFixture.Start, "o2"));
        f.Processor.Process(current);

        var flags = subscription.Drain(100).Observations.Select(o => o.Flags).ToList();
        Assert.Equal([ObservationFlags.None, ObservationFlags.OutOfOrder, ObservationFlags.Duplicate], flags);
    }

    [Fact]
    public void On_change_mode_delivers_only_value_availability_or_quality_transitions()
    {
        var f = new TestFixture();
        f.Processor.Process(TestFixture.Make("unit-a", 5, TestFixture.Start, "o1"));
        var outcome = f.Live.Subscribe("c1", Request("s1", DeliveryMode.OnChange));
        Assert.Equal(5, outcome.Snapshot.Single().Latest!.Value!.Value.GetInt32());
        var subscription = outcome.Subscription!;

        f.Processor.Process(TestFixture.Make("unit-a", 5, TestFixture.Start.AddSeconds(1), "o2"));  // unchanged vs snapshot
        var changed = TestFixture.Make("unit-a", 6, TestFixture.Start.AddSeconds(2), "o3");
        f.Processor.Process(changed);                                                              // value change
        f.Processor.Process(changed);                                                              // duplicate only
        f.Processor.Process(TestFixture.Make("unit-a", 6, TestFixture.Start.AddSeconds(1), "o4")); // quality: out of order
        f.Processor.Process(TestFixture.Make("unit-a", 6, TestFixture.Start.AddSeconds(3), "o5")); // quality back to normal
        f.Processor.Process(TestFixture.Make("unit-a", 6, TestFixture.Start.AddSeconds(4), "o6")); // unchanged

        var delivered = subscription.Drain(100).Observations;
        Assert.Equal([6, 6, 6], delivered.Select(o => o.Value!.Value.GetInt32()));
        Assert.Equal([ObservationFlags.None, ObservationFlags.OutOfOrder, ObservationFlags.None], delivered.Select(o => o.Flags));
    }

    [Fact]
    public void On_change_mode_without_snapshot_delivers_the_first_observation()
    {
        var f = new TestFixture();
        f.Processor.Process(TestFixture.Make("unit-a", 5, TestFixture.Start, "o1"));
        var subscription = f.Live.Subscribe("c1", new SubscribeSignalsRequest("s1", [LevelA], DeliveryMode.OnChange, IncludeSnapshot: false)).Subscription!;
        f.Processor.Process(TestFixture.Make("unit-a", 5, TestFixture.Start.AddSeconds(1), "o2"));
        f.Processor.Process(TestFixture.Make("unit-a", 5, TestFixture.Start.AddSeconds(2), "o3"));
        Assert.Single(subscription.Drain(100).Observations);
    }

    [Fact]
    public void On_change_mode_compares_values_semantically()
    {
        var f = new TestFixture(catalog: TestFixture.ExtendedCatalog());
        var x = new StreamKey(TestFixture.ProviderId, "unit-a", "a.reading-x");
        var readings = new StreamKey(TestFixture.ProviderId, "unit-a", "a.readings");
        f.Processor.Process(Raw("""{"x":3,"y":1}""", 0));
        var subscription = f.Live.Subscribe("c1", Request("s1", DeliveryMode.OnChange, x, readings)).Subscription!;

        f.Processor.Process(Raw("""{"y":1.0,"x":3.0}""", 1));  // same numbers, other spelling and property order
        Assert.Empty(subscription.Drain(100).Observations);

        f.Processor.Process(Raw("""{"y":1,"x":4}""", 2));
        Assert.Equal([x, readings], subscription.Drain(100).Observations.Select(o => new StreamKey(o.ProviderId, o.EntityId, o.SignalId)));
    }

    [Fact]
    public void Queue_records_the_enqueue_time_of_the_oldest_pending_observation()
    {
        var f = new TestFixture();
        var subscription = f.Live.Subscribe("c1", Request("s1")).Subscription!;
        Assert.Null(subscription.OldestPendingSince);

        f.Time.Advance(TimeSpan.FromMilliseconds(10));
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        f.Time.Advance(TimeSpan.FromMilliseconds(40));
        f.Processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start.AddSeconds(1)));

        Assert.Equal(TestFixture.Start.AddMilliseconds(10), subscription.OldestPendingSince);
        subscription.Drain(1);
        Assert.Equal(TestFixture.Start.AddMilliseconds(50), subscription.OldestPendingSince);
        subscription.Drain(1);
        Assert.Null(subscription.OldestPendingSince);
    }

    [Fact]
    public void Latest_mode_counts_a_coalesced_stream_from_its_first_pending_observation()
    {
        var f = new TestFixture();
        var x = new StreamKey(TestFixture.ProviderId, "unit-a", "a.reading-x");
        var subscription = f.Live.Subscribe("c1", new SubscribeSignalsRequest("s1", [LevelA, x], DeliveryMode.Latest, 100, IncludeSnapshot: false)).Subscription!;

        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        f.Time.Advance(TimeSpan.FromMilliseconds(30));
        f.Processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start.AddSeconds(1)));
        f.Time.Advance(TimeSpan.FromMilliseconds(30));
        f.Processor.Process(TestFixture.Make("unit-a", 3, TestFixture.Start.AddSeconds(2)));

        // Coalesced to the newest state per stream, still pending since the first one.
        Assert.Equal(2, subscription.PendingCount);
        Assert.Equal(TestFixture.Start, subscription.OldestPendingSince);
        var drained = subscription.Drain(100).Observations;
        Assert.Equal(3, drained.Single(o => o.SignalId == "a.level").Value!.Value.GetInt32());
        Assert.Null(subscription.OldestPendingSince);

        f.Time.Advance(TimeSpan.FromMilliseconds(5));
        f.Processor.Process(TestFixture.Make("unit-a", 4, TestFixture.Start.AddSeconds(3)));
        Assert.Equal(TestFixture.Start.AddMilliseconds(65), subscription.OldestPendingSince);
    }

    [Fact]
    public void Seal_returns_every_outstanding_loss_and_admits_nothing_afterwards()
    {
        var f = new TestFixture(new IngestionOptions { SubscriptionQueueCapacity = 3 });
        var x = new StreamKey(TestFixture.ProviderId, "unit-a", "a.reading-x");
        var subscription = f.Live.Subscribe("c1", Request("s1", DeliveryMode.EveryObservation, LevelA, x)).Subscription!;

        // Two observations per report: 8 routed into a queue of 3, so 5 are dropped and 3 remain queued.
        for (var i = 0; i < 4; i++)
        {
            f.Processor.Process(TestFixture.Make("unit-a", i, TestFixture.Start.AddSeconds(i)));
        }

        var seal = subscription.Seal();
        Assert.Equal(5, seal.Lost);
        Assert.Equal(3, seal.Pending);
        Assert.Equal(8, seal.Total);

        f.Processor.Process(TestFixture.Make("unit-a", 9, TestFixture.Start.AddSeconds(9)));
        Assert.Equal(0, subscription.PendingCount);
        Assert.Null(subscription.OldestPendingSince);
        var after = subscription.Drain(100);
        Assert.Empty(after.Observations);
        Assert.Equal(0, after.Lost);
        Assert.Equal(new QueueSeal(0, 0), subscription.Seal());
    }

    [Fact]
    public void Stale_holder_cannot_release_a_replacement_with_the_same_id()
    {
        var f = new TestFixture();
        var old = f.Live.Subscribe("c1", Request("s1")).Subscription!;
        Assert.True(f.Live.Unsubscribe("c1", "s1"));
        var replacement = f.Live.Subscribe("c1", Request("s1")).Subscription!;

        Assert.False(f.Live.Unsubscribe(old));
        Assert.Equal(1, f.Live.SubscriptionCount);
        Assert.False(replacement.IsClosed);
        Assert.True(f.Live.Unsubscribe(replacement));
        Assert.Equal(0, f.Live.SubscriptionCount);
        Assert.Equal(0, f.Live.InterestedStreamCount);
    }

    private static Provider.Abstractions.IncomingReport Raw(string readings, int second)
    {
        using var doc = System.Text.Json.JsonDocument.Parse($$"""{"sampleLevel":1,"available":true,"phase":"survey","readings":{{readings}}}""");
        return new Provider.Abstractions.IncomingReport(TestFixture.ProviderId, "unit-a", "a.overview", 1, doc.RootElement, TestFixture.Start.AddSeconds(second), "run-1", $"r{second}");
    }
}
