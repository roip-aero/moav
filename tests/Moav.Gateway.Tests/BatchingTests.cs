using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Application;
using Moav.Application.Catalog;
using Moav.Application.Ingestion;
using Moav.Application.Live;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Hubs;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests;

/// <summary>
/// Deterministic batching decisions: item and exact serialized size limits with the real envelope, the bounded single-item
/// exception, and the delay counted from the enqueue time of the oldest pending observation.
/// </summary>
public sealed class BatchingTests
{
    private const string SessionId = "gw-session-1";
    private const int MaxReportBytes = 512 * 1024;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

    // A long subscription ID makes the envelope visibly part of the measured size.
    private static readonly string SubscriptionId = new('s', 128);

    [Fact]
    public void Escaping_a_valid_report_does_not_consume_its_metadata_allowance()
    {
        const int limit = 256 * 1024;
        static ReportObservation Report(int size)
        {
            using var json = JsonDocument.Parse("""{"x":"X"}""".Replace("X", new string('<', size - 8), StringComparison.Ordinal));
            return new("source", "entity", "report", "catalog", 1, null, null, SessionId, 1, "ref", T0, T0, json.RootElement.Clone(), Validity.Valid, ObservationFlags.None);
        }
        var valid = Report(limit);
        var invalid = Report(limit + 1);
        int Envelope(long sequence) => JsonSerializer.SerializeToUtf8Bytes(new ReportBatch(SessionId, 1, "r", 1, sequence, []), MoavJson.Options).Length;
        var plan = BatchPlanner.Plan(new[] { valid, invalid }, 1, Envelope, limit);
        Assert.Same(valid, Assert.Single(Assert.Single(plan.Batches).Observations));
        Assert.Same(invalid, Assert.Single(plan.Undeliverable));
    }

    [Fact]
    public void Batches_split_at_500_items_with_consecutive_sequences()
    {
        var observations = Enumerable.Range(1, 1_200).Select(i => Observation(i, "v")).ToList();

        var plan = Plan(observations, nextSequence: 4);

        Assert.Equal([500, 500, 200], plan.Batches.Select(b => b.Observations.Count));
        Assert.Equal([4L, 5L, 6L], plan.Batches.Select(b => b.BatchSequence));
        Assert.Empty(plan.Undeliverable);
        AssertExactSizes(plan);
    }

    [Fact]
    public void A_batch_of_exactly_256_KiB_including_the_envelope_is_one_batch_and_one_more_byte_splits_it()
    {
        var exact = FillTo(BatchPlanner.MaxBytes);
        var exactPlan = Plan(exact, nextSequence: 1);
        var single = Assert.Single(exactPlan.Batches);
        Assert.Equal(BatchPlanner.MaxBytes, single.SerializedBytes);
        Assert.Equal(BatchPlanner.MaxBytes, Serialized(single).Length);

        var over = FillTo(BatchPlanner.MaxBytes + 1);
        Assert.Equal(BatchPlanner.MaxBytes + 1, Serialized(new PlannedBatch<SignalObservation>(1, over, 0)).Length);
        var overPlan = Plan(over, nextSequence: 1);
        Assert.Equal([3, 1], overPlan.Batches.Select(b => b.Observations.Count));
        Assert.Equal([1L, 2L], overPlan.Batches.Select(b => b.BatchSequence));
        AssertExactSizes(overPlan);
        Assert.All(overPlan.Batches, b => Assert.True(b.SerializedBytes <= BatchPlanner.MaxBytes));
    }

    [Fact]
    public void Mixed_sizes_never_exceed_the_limit_when_serialized()
    {
        var observations = Enumerable.Range(1, 300).Select(i => Observation(i, new string('x', i * 37 % 9_000))).ToList();

        var plan = Plan(observations, nextSequence: 1);

        Assert.True(plan.Batches.Count > 1);
        Assert.Equal(observations, plan.Batches.SelectMany(b => b.Observations));
        AssertExactSizes(plan);
        Assert.All(plan.Batches, b => Assert.True(b.SerializedBytes <= BatchPlanner.MaxBytes, $"{b.SerializedBytes}"));
    }

    [Fact]
    public void An_observation_too_large_for_any_batch_but_within_the_report_limit_is_sent_alone()
    {
        List<SignalObservation> observations = [Observation(1, "a"), Observation(2, new string('x', 300 * 1024)), Observation(3, "b")];

        var plan = Plan(observations, nextSequence: 1);

        Assert.Equal([1, 1, 1], plan.Batches.Select(b => b.Observations.Count));
        Assert.True(plan.Batches[1].SerializedBytes > BatchPlanner.MaxBytes);
        Assert.Empty(plan.Undeliverable);
        AssertExactSizes(plan);
    }

    [Fact]
    public void An_observation_beyond_the_single_item_exception_is_undeliverable_with_everything_after_it()
    {
        var huge = Observation(2, new string('x', MaxReportBytes + BatchPlanner.ObservationEnvelopeAllowance));
        List<SignalObservation> observations = [Observation(1, "a"), huge, Observation(3, "b")];

        var plan = Plan(observations, nextSequence: 1);

        Assert.Equal(1, Assert.Single(plan.Batches).Observations[0].IngestionSequence);
        Assert.Equal([2L, 3L], plan.Undeliverable.Select(o => o.IngestionSequence));
    }

    [Fact]
    public void Delay_is_counted_from_the_enqueue_time_of_the_oldest_pending_observation_when_the_loop_wakes_late()
    {
        var report = Fixtures.Report("valid-unit-a-1");
        var time = new FakeTimeProvider(report.SourceTimestamp!.Value.AddSeconds(1));
        var options = new IngestionOptions();
        var catalog = CatalogCompiler.Compile(Fixtures.Catalog(), "batching-test");
        var live = new LiveState(catalog, time, options);
        var processor = new IngestionProcessor(catalog, live, time, options, new IngestionDiagnostics(16), SessionId);
        var subscription = live.Subscribe("c1", new SubscribeSignalsRequest(
            "s", [new StreamKey("demo.uav-a", "unit-a", "a.level")], DeliveryMode.EveryObservation, IncludeSnapshot: false)).Subscription!;
        var maxDelay = TimeSpan.FromMilliseconds(SubscriptionDispatcher.MaxBatchDelayMs);
        Assert.Equal(TimeSpan.Zero, BatchTiming.DelayFor(subscription.OldestPendingSince, subscription.PendingCount, time.GetUtcNow(), maxDelay));

        var enqueued = time.GetUtcNow();
        Assert.True(processor.Process(report).Accepted);

        // The delivery loop only wakes 40 ms later: 10 ms remain, not a fresh 50 ms.
        time.Advance(TimeSpan.FromMilliseconds(40));
        Assert.True(processor.Process(new IncomingReport(report.ProviderId, report.EntityId, report.ReportId, report.SchemaVersion, report.Data,
            report.SourceTimestamp!.Value.AddMilliseconds(500), report.SourceSessionId, "second")).Accepted);
        Assert.Equal(enqueued, subscription.OldestPendingSince);
        Assert.Equal(TimeSpan.FromMilliseconds(10), BatchTiming.DelayFor(subscription.OldestPendingSince, subscription.PendingCount, time.GetUtcNow(), maxDelay));

        // Woken after the deadline: deliver immediately.
        time.Advance(TimeSpan.FromMilliseconds(30));
        Assert.Equal(TimeSpan.Zero, BatchTiming.DelayFor(subscription.OldestPendingSince, subscription.PendingCount, time.GetUtcNow(), maxDelay));

        // After draining the oldest, the next one's own enqueue time counts.
        Assert.Single(subscription.Drain(1).Observations);
        Assert.Equal(enqueued.AddMilliseconds(40), subscription.OldestPendingSince);
        Assert.Equal(TimeSpan.FromMilliseconds(20), BatchTiming.DelayFor(subscription.OldestPendingSince, subscription.PendingCount, time.GetUtcNow(), maxDelay));
    }

    [Fact]
    public void Latest_interval_is_counted_from_when_the_stream_first_became_pending()
    {
        var report = Fixtures.Report("valid-unit-a-1");
        var time = new FakeTimeProvider(report.SourceTimestamp!.Value.AddSeconds(1));
        var options = new IngestionOptions();
        var catalog = CatalogCompiler.Compile(Fixtures.Catalog(), "batching-test");
        var live = new LiveState(catalog, time, options);
        var processor = new IngestionProcessor(catalog, live, time, options, new IngestionDiagnostics(16), SessionId);
        var subscription = live.Subscribe("c1", new SubscribeSignalsRequest(
            "s", [new StreamKey("demo.uav-a", "unit-a", "a.level")], DeliveryMode.Latest, 100, IncludeSnapshot: false)).Subscription!;
        var interval = TimeSpan.FromMilliseconds(subscription.Delivery.IntervalMs!.Value);
        TimeSpan Delay() => BatchTiming.DelayFor(subscription.OldestPendingSince, subscription.PendingCount, time.GetUtcNow(), interval);

        Assert.True(processor.Process(report).Accepted);

        // The loop wakes 70 ms late: 30 ms of the interval remain, not a fresh 100 ms.
        time.Advance(TimeSpan.FromMilliseconds(70));
        Assert.Equal(TimeSpan.FromMilliseconds(30), Delay());

        // A newer state coalesces into the pending one and does not restart the interval.
        time.Advance(TimeSpan.FromMilliseconds(10));
        Assert.True(processor.Process(new IncomingReport(report.ProviderId, report.EntityId, report.ReportId, report.SchemaVersion, report.Data,
            report.SourceTimestamp!.Value.AddMilliseconds(500), report.SourceSessionId, "newer")).Accepted);
        Assert.Equal(1, subscription.PendingCount);
        Assert.Equal(TimeSpan.FromMilliseconds(20), Delay());

        // Overdue (for example after a slow snapshot or send): deliver at once.
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(TimeSpan.Zero, Delay());
    }

    [Fact]
    public void Only_normal_batches_flush_early_when_full()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(100), BatchTiming.DelayFor(T0, BatchPlanner.MaxItems, T0, TimeSpan.FromMilliseconds(100), latest: true));
        Assert.Equal(TimeSpan.Zero, BatchTiming.DelayFor(T0, BatchPlanner.MaxItems, T0, TimeSpan.FromMilliseconds(50)));
        Assert.Equal(TimeSpan.FromMilliseconds(50), BatchTiming.DelayFor(T0, BatchPlanner.MaxItems - 1, T0, TimeSpan.FromMilliseconds(50)));
    }

    private static BatchPlan<SignalObservation> Plan(IReadOnlyList<SignalObservation> observations, long nextSequence) =>
        BatchPlanner.Plan(observations, nextSequence, Envelope, MaxReportBytes);

    private static int Envelope(long sequence) => Serialized(new PlannedBatch<SignalObservation>(sequence, [], 0)).Length;

    private static byte[] Serialized(PlannedBatch<SignalObservation> planned) => JsonSerializer.SerializeToUtf8Bytes(
        new SignalBatch(SessionId, 7, SubscriptionId, 3, planned.BatchSequence, planned.Observations), MoavJson.Options);

    private static void AssertExactSizes(BatchPlan<SignalObservation> plan) =>
        Assert.All(plan.Batches, b => Assert.Equal(Serialized(b).Length, b.SerializedBytes));

    /// <summary>Four observations whose full serialized batch (sequence 1) is exactly <paramref name="total"/> bytes.</summary>
    private static List<SignalObservation> FillTo(int total)
    {
        List<SignalObservation> observations = [.. Enumerable.Range(1, 3).Select(i => Observation(i, new string('x', 60_000)))];
        var empty = BatchPlanner.SerializedSize(Observation(4, string.Empty));
        var used = Envelope(1) + observations.Sum(BatchPlanner.SerializedSize) + observations.Count;
        observations.Add(Observation(4, new string('x', total - used - empty)));
        return observations;
    }

    private static SignalObservation Observation(long sequence, string value) => new(
        "example.source", "unit-1", "example.signal", "example.report", $"occ-{sequence}", "r1", SessionId, sequence,
        T0, T0, T0, JsonSerializer.SerializeToElement(value), Availability.Present, Validity.Valid, ObservationFlags.None);
}
