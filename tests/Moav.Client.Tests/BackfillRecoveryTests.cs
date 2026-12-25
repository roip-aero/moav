using System.Net;
using Moav.Client.Internal;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;
using static Moav.Client.Tests.SubscriptionHarness;

namespace Moav.Client.Tests;

/// <summary>Historical backfill after a reconnect, against a scripted history API.</summary>
public sealed class BackfillRecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RecoveryOptions Recovery(int capacity = 1024, int? checkpoint = 0) =>
        new(RecoveryMode.HistoricalBackfill, TimeSpan.FromMinutes(1), capacity, checkpoint is { } token ? Position(token) : null);

    /// <summary>A live handle that is interrupted, resumed and re-acknowledged, ready to backfill.</summary>
    private static SignalSubscription Resumed(
        SubscriptionHarness harness,
        RecoveryOptions? recovery = null,
        bool sink = true,
        bool reports = false,
        int capacity = 16,
        QualityPolicy quality = QualityPolicy.AllObservations)
    {
        var handle = harness.Create(sink: sink, reports: reports, capacity: capacity, recovery: recovery ?? Recovery(), quality: quality);
        GoLive(handle);
        Interrupt(harness, handle, 1);
        return handle;
    }

    private static void Interrupt(SubscriptionHarness harness, SignalSubscription handle, long epoch)
    {
        Assert.True(handle.Interrupt(new MoavConnectionException("lost")));
        harness.Time.Now += TimeSpan.FromSeconds(1);
        Assert.True(handle.Resume(epoch, "t"));
        GoLive(handle);
        Assert.Equal(SubscriptionStatus.Recovering, handle.Status);
        harness.Delivered.Clear();
    }

    private static Task BackfillAsync(SubscriptionHarness harness, SignalSubscription handle) =>
        handle.BackfillAsync(harness.Time, Timeout.InfiniteTimeSpan, Ct);

    private static string[] References(SubscriptionHarness harness) =>
        harness.Delivered.OfType<SignalBatch>().SelectMany(b => b.Observations).Select(o => o.ObservationRef).ToArray();

    [Fact]
    public async Task Missed_occurrences_are_delivered_once_across_both_scans_and_the_live_buffer()
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness);
        var now = harness.Time.Now;
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 2, lagMs: 10));
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 3));
        harness.Pages.Enqueue(Page(Position(2), true, Occurrence(1, now)));
        harness.Pages.Enqueue(Page(Position(2), false, Occurrence(2, now)));
        harness.Pages.Enqueue(Page(Position(3), false, Occurrence(3, now)));
        // Live data arriving during the scan is held, and its overlap with history is delivered once.
        handle.OnBatch(Batch(1, Signal(102, "h2", received: now), Signal(200, "live", received: now)));
        Assert.Empty(harness.Delivered);

        await BackfillAsync(harness, handle);

        Assert.Equal(["h1", "h2", "h3", "live"], References(harness));
        Assert.Equal(new RecoveryOutcome(Position(3), true, false, null), handle.LastRecovery);
        Assert.Equal(SubscriptionStatus.Live, handle.Status);

        // After recovery, a repeat of a recovered occurrence is suppressed and new data is delivered.
        handle.OnBatch(Batch(2, Signal(103, "h3", received: now)));
        handle.OnBatch(Batch(3, Signal(201, "next", received: now)));
        Assert.Equal(["h1", "h2", "h3", "live", "next"], References(harness));
    }

    [Theory]
    [InlineData(QualityPolicy.ValidMeasurements, new[] { "h4" })]
    [InlineData(QualityPolicy.ExcludeDuplicates, new[] { "h2", "h3", "h4" })]
    [InlineData(QualityPolicy.AllObservations, new[] { "h1", "h2", "h3", "h4" })]
    public async Task Recovered_observations_follow_the_quality_policy(QualityPolicy quality, string[] expected)
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness, quality: quality);
        var now = harness.Time.Now;
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 4));
        harness.Pages.Enqueue(Page(Position(4), false,
            Occurrence(1, now, Signal(101, "h1", received: now, flags: ObservationFlags.Duplicate)),
            Occurrence(2, now, Signal(102, "h2", received: now, flags: ObservationFlags.OutOfOrder)),
            Occurrence(3, now, Signal(103, "h3", received: now, validity: Validity.Invalid)),
            Occurrence(4, now, Signal(104, "h4", received: now))));
        harness.Pages.Enqueue(Page(Position(4), false));

        await BackfillAsync(harness, handle);

        Assert.Equal(expected, References(harness));
        Assert.True(handle.LastRecovery!.Complete, handle.LastRecovery.Reason);
    }

    [Fact]
    public async Task A_report_subscription_recovers_reports()
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness, reports: true, quality: QualityPolicy.ExcludeDuplicates);
        var now = harness.Time.Now;
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 3));
        var unselected = new HistoryOccurrence(Position(2), Report(102, "h2", "other", received: now), []);
        var duplicate = new HistoryOccurrence(Position(3), Report(103, "h3", received: now, flags: ObservationFlags.Duplicate), []);
        harness.Pages.Enqueue(Page(Position(3), false, Occurrence(1, now), unselected, duplicate));
        handle.OnReports(Reports(1, Report(101, "h1", received: now)));

        await BackfillAsync(harness, handle);

        var batch = Assert.Single(harness.Delivered.OfType<ReportBatch>());
        Assert.Equal("h1", Assert.Single(batch.Observations).ObservationRef);
        Assert.True(handle.LastRecovery!.Complete, handle.LastRecovery.Reason);
    }

    [Fact]
    public async Task Unknown_coverage_is_polled_until_the_recorder_catches_up()
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness);
        harness.Availability.Enqueue(Coverage(Continuity.Unknown, 0));
        harness.Availability.Enqueue(Coverage(Continuity.Unknown, 0));
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 1));
        harness.Pages.Enqueue(Page(Position(1), false, Occurrence(1, harness.Time.Now)));

        await BackfillAsync(harness, handle);

        Assert.Equal(["h1"], References(harness));
        Assert.True(handle.LastRecovery!.Complete);
    }

    [Theory]
    [InlineData(Continuity.Partial, false)]
    [InlineData(Continuity.Unknown, true)]
    public async Task Gaps_in_coverage_are_recovered_as_far_as_possible_and_disclosed(Continuity status, bool gap)
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness);
        harness.Availability.Enqueue(Coverage(status, 1, gap: gap));
        harness.Pages.Enqueue(Page(Position(1), false, Occurrence(1, harness.Time.Now)));

        await BackfillAsync(harness, handle);

        Assert.Equal(["h1"], References(harness));
        Assert.False(handle.LastRecovery!.Complete);
        Assert.Equal("Incomplete recording coverage", handle.LastRecovery.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("foreign")]
    public async Task An_unusable_checkpoint_requires_a_snapshot(string? lineage)
    {
        await using var harness = new SubscriptionHarness();
        var recovery = lineage is null ? Recovery(checkpoint: null) : Recovery();
        var handle = Resumed(harness, recovery);
        harness.Availability.Enqueue(Coverage(Continuity.Unknown, 7, lineage: lineage ?? "l"));

        await BackfillAsync(harness, handle);

        Assert.Equal(new RecoveryOutcome(Position(7, lineage ?? "l"), false, true, HistoryErrors.ForeignCheckpoint), handle.LastRecovery);
        Assert.Equal(0, harness.PageRequests);
    }

    [Fact]
    public async Task An_expired_checkpoint_requires_a_snapshot()
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness);
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 5));
        harness.Pages.Enqueue(() => FakeHandler.Problem(HttpStatusCode.Gone, HistoryErrors.ExpiredCheckpoint));

        await BackfillAsync(harness, handle);

        Assert.Equal(new RecoveryOutcome(Position(5), false, true, HistoryErrors.ExpiredCheckpoint), handle.LastRecovery);
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
    }

    [Theory]
    [InlineData("through")]
    [InlineData("empty")]
    [InlineData("lineage")]
    [InlineData("repeat")]
    [InlineData("signal")]
    [InlineData("short")]
    public async Task A_malformed_recovery_page_leaves_an_incomplete_outcome(string fault)
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness);
        var now = harness.Time.Now;
        var through = Position(2);
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 2));
        harness.Pages.Enqueue(fault switch
        {
            "through" => Page(Position(3), false),
            "empty" => Page(through, true),
            "lineage" => Page(through, false, Occurrence(1, now) with { Position = Position(1, "x") }),
            "repeat" => Page(through, false, Occurrence(0, now)),
            "signal" => Page(through, false, Occurrence(1, now, Signal(101, "elsewhere"))),
            _ => Page(through, false, Occurrence(1, now)),
        });

        await BackfillAsync(harness, handle);

        Assert.False(handle.LastRecovery!.Complete);
        Assert.False(handle.LastRecovery.SnapshotRequired);
        Assert.Contains("recovery", handle.LastRecovery.Reason!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
    }

    [Fact]
    public async Task An_outage_longer_than_the_window_is_disclosed_and_older_data_is_skipped()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(sink: true, recovery: Recovery());
        GoLive(handle);
        Assert.True(handle.Interrupt(new MoavConnectionException("lost")));
        harness.Time.Now += TimeSpan.FromMinutes(5);
        handle.Resume(1, "t");
        GoLive(handle);
        harness.Delivered.Clear();
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 2));
        harness.Pages.Enqueue(Page(Position(2), false,
            Occurrence(1, harness.Time.Now - TimeSpan.FromMinutes(3)),
            Occurrence(2, harness.Time.Now)));

        await BackfillAsync(harness, handle);

        Assert.Equal(["h2"], References(harness));
        Assert.Equal("Recovery window exceeded", handle.LastRecovery!.Reason);
    }

    [Fact]
    public async Task A_later_recovery_starts_from_the_previous_checkpoint()
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness);
        var now = harness.Time.Now;
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 1));
        harness.Pages.Enqueue(Page(Position(1), false, Occurrence(1, now)));
        await BackfillAsync(harness, handle);

        Interrupt(harness, handle, 2);
        harness.Availability.Clear();
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 2));
        harness.Pages.Clear();
        harness.Pages.Enqueue(Page(Position(2), false, Occurrence(2, now)));
        await BackfillAsync(harness, handle);

        Assert.Equal(["h2"], References(harness));
        Assert.Equal(Position(2), handle.LastRecovery!.Checkpoint);
    }

    [Fact]
    public async Task Too_much_live_data_during_the_scan_is_disclosed()
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness, Recovery(capacity: 1));
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 0));
        handle.OnBatch(Batch(1, Signal(1)));
        handle.OnBatch(Batch(2, Signal(2)));

        await BackfillAsync(harness, handle);

        Assert.Equal(["o1"], References(harness));
        Assert.Equal("Recovery buffer overflow", handle.LastRecovery!.Reason);
        Assert.Equal(1, handle.DroppedBatches);
    }

    [Fact]
    public async Task A_full_delivery_buffer_stops_the_scan_without_advancing_past_the_loss()
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness, sink: false, capacity: 1);
        var now = harness.Time.Now;
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 2));
        harness.Pages.Enqueue(Page(Position(2), false, Occurrence(1, now), Occurrence(2, now)));
        handle.OnBatch(Batch(1, Signal(50, received: now)));

        await BackfillAsync(harness, handle);

        Assert.Equal("Delivery buffer overflow", handle.LastRecovery!.Reason);
        Assert.Equal(Position(1), handle.LastRecovery.Checkpoint);
        // The held live batch did not fit either, and is counted rather than lost silently.
        Assert.Equal(1, handle.DroppedBatches);
    }

    [Fact]
    public async Task Missing_live_batches_and_dropped_batches_make_the_recovery_incomplete()
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness);
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 0));
        handle.OnBatch(Batch(3, Signal(1)));

        await BackfillAsync(harness, handle);

        Assert.Equal("Missing live batches", handle.LastRecovery!.Reason);
    }

    [Fact]
    public async Task Drops_before_an_interruption_are_disclosed_by_the_next_recovery()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(capacity: 1, policy: SubscriptionOverflowPolicy.DropOldest, recovery: Recovery());
        GoLive(handle);
        handle.OnBatch(Batch(1, Signal(1)));
        handle.OnBatch(Batch(2, Signal(2)));
        Interrupt(harness, handle, 1);
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 0));

        await BackfillAsync(harness, handle);

        Assert.Equal("Live buffer overflow", handle.LastRecovery!.Reason);
    }

    [Fact]
    public async Task A_recovery_that_exceeds_its_deadline_says_so()
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness);
        // The recorder never reaches the end of the range; a zero deadline is one the clock reaches at once.
        harness.Availability.Enqueue(Coverage(Continuity.Unknown, 0));

        await handle.BackfillAsync(harness.Time, TimeSpan.FromSeconds(1), Ct);

        Assert.Equal("Recovery timed out", handle.LastRecovery!.Reason);
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
    }

    [Fact]
    public async Task A_handle_that_ended_during_the_scan_records_no_outcome()
    {
        await using var harness = new SubscriptionHarness();
        var handle = Resumed(harness);
        harness.Availability.Enqueue(Coverage(Continuity.Complete, 1));
        harness.Pages.Enqueue(() =>
        {
            handle.Terminate(SubscriptionStatus.Closed, null);
            return Page(Position(1), false, Occurrence(1, harness.Time.Now))();
        });

        await BackfillAsync(harness, handle);

        Assert.Null(handle.LastRecovery);
        Assert.Empty(harness.Delivered);
        Assert.Equal(SubscriptionStatus.Closed, handle.Status);
    }

    [Fact]
    public async Task Recovery_without_backfill_delivers_live_batches_directly()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(sink: true, recovery: new(RecoveryMode.LiveOnly));
        GoLive(handle);
        handle.Interrupt(new MoavConnectionException("lost"));
        Assert.True(handle.Resume(1, "t"));
        Assert.False(handle.Request.IncludeSnapshot);
        handle.Accept(Ack());
        harness.Delivered.Clear();

        handle.OnBatch(Batch(1, Signal(1)));

        Assert.Single(harness.Delivered);
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        Assert.Null(handle.LastRecovery);
    }
}
