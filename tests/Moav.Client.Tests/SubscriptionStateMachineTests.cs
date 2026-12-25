using Moav.Client.Internal;
using Moav.Contracts.History;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;
using static Moav.Client.Tests.SubscriptionHarness;

namespace Moav.Client.Tests;

/// <summary>The handle's protocol rules, one hub event at a time.</summary>
public sealed class SubscriptionStateMachineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void AssertFaulted(SignalSubscription handle, string code)
    {
        Assert.Equal(SubscriptionStatus.Faulted, handle.Status);
        Assert.Equal(code, Assert.IsType<MoavSubscriptionException>(handle.Failure).Code);
    }

    [Fact]
    public async Task Events_that_precede_the_acknowledgement_are_applied_in_order_by_it()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(sink: true);
        Assert.Throws<InvalidOperationException>(() => handle.Ack);

        handle.OnSnapshot(Chunk(5, State()));
        handle.OnSnapshotComplete(Complete(5));
        handle.OnBatch(Batch(1, Signal(6)));
        Assert.False(handle.OnGap(Gap(closed: true, generation: 9)));
        Assert.Equal(SubscriptionStatus.Pending, handle.Status);
        Assert.Empty(harness.Delivered);

        Assert.True(handle.Accept(Ack()));

        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        Assert.Equal(5, handle.Snapshot!.BoundarySequence);
        Assert.Collection(harness.Delivered, x => Assert.IsType<SignalSnapshot>(x), x => Assert.IsType<SignalBatch>(x));
        // The gap of another generation is not this subscription's.
        Assert.Equal(1, handle.DiscardedEvents);
        Assert.Null(handle.LastDeliveryGap);
    }

    [Fact]
    public async Task A_closing_gap_held_before_the_acknowledgement_ends_the_replay()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(snapshot: false);
        handle.OnGap(Gap(lost: 4));
        handle.OnBatch(Batch(1, Signal(1)));

        Assert.True(handle.Accept(Ack()));

        AssertFaulted(handle, MoavSubscriptionException.DeliveryGapCode);
        Assert.Equal(4, handle.LostObservations);
    }

    [Fact]
    public async Task A_violation_among_held_events_stops_the_replay_and_faults()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(sink: true);
        handle.OnSnapshot(Chunk(0, State(Other)));
        handle.OnSnapshotComplete(Complete(0));

        Assert.True(handle.Accept(Ack()));

        AssertFaulted(handle, MoavSubscriptionException.ProtocolErrorCode);
        Assert.Empty(harness.Delivered);
    }

    [Fact]
    public async Task The_events_held_before_the_acknowledgement_are_bounded()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(capacity: 1);
        for (var i = 0; i < SignalSubscription.MaxEarlyEvents + 1; i++)
        {
            handle.OnBatch(Batch(i + 1, Signal(i + 1)));
        }

        Assert.Equal(SubscriptionStatus.Pending, handle.Status);
        handle.OnBatch(Batch(5000, Signal(5000)));

        AssertFaulted(handle, MoavSubscriptionException.BufferOverflowCode);
        Assert.Equal(1, handle.DiscardedEvents);
    }

    [Fact]
    public async Task Only_the_first_identity_is_accepted()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create();

        Assert.False(handle.Accept(Ack(id: "someone-else")));
        Assert.Null(handle.EventAck);
        Assert.True(handle.Accept(Ack()));
        Assert.True(handle.Accept(Ack()));
        Assert.False(handle.Accept(Ack(generation: 2)));
        Assert.False(handle.Accept(Ack(revision: 7)));
        Assert.False(handle.Accept(Ack(session: "gw-2")));
        Assert.False(handle.Accept(Ack(accepted: false)));

        Assert.Equal(5, handle.DiscardedEvents);
        Assert.Equal(SubscriptionStatus.Initializing, handle.Status);
    }

    [Fact]
    public async Task Events_of_another_identity_are_discarded()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(sink: true);
        GoLive(handle);
        harness.Delivered.Clear();
        var batch = Batch(1, Signal(1));

        handle.OnBatch(batch with { GatewaySessionId = "gw-2" });
        handle.OnBatch(batch with { Generation = 2 });
        handle.OnBatch(batch with { SubscriptionId = "other" });
        handle.OnBatch(batch with { SubscriptionRevision = 2 });
        handle.OnSnapshot(Chunk(0, State()) with { Generation = 2 });
        handle.OnSnapshotComplete(Complete(0) with { Generation = 2 });

        Assert.Equal(6, handle.DiscardedEvents);
        Assert.Empty(harness.Delivered);
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
    }

    [Fact]
    public async Task Nothing_is_applied_after_the_snapshot_completed_or_for_another_boundary()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create();
        handle.Accept(Ack());
        handle.OnSnapshot(Chunk(5, State()));
        handle.OnSnapshot(Chunk(6, State(Other)));
        handle.OnSnapshotComplete(Complete(6));
        handle.OnBatch(Batch(1, Signal(9)));
        Assert.Equal(SubscriptionStatus.Initializing, handle.Status);
        Assert.Equal(3, handle.DiscardedEvents);

        handle.OnSnapshotComplete(Complete(5));
        handle.OnSnapshot(Chunk(5, State()));
        handle.OnSnapshotComplete(Complete(5));

        Assert.Equal(5, handle.DiscardedEvents);
        Assert.Single(handle.Snapshot!.States);
    }

    [Fact]
    public async Task A_subscription_without_a_snapshot_is_live_at_once_and_ignores_snapshot_events()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(snapshot: false);

        Assert.True(handle.Accept(Ack()));
        handle.OnSnapshot(Chunk(0, State()));
        handle.OnSnapshotComplete(Complete(0));

        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        Assert.Null(await handle.SnapshotReady);
        Assert.Equal(2, handle.DiscardedEvents);
    }

    public static TheoryData<string> InvalidSnapshots => ["null state", "unselected", "latest", "last valid", "beyond boundary", "twice", "missing"];

    [Theory]
    [MemberData(nameof(InvalidSnapshots))]
    public async Task An_invalid_snapshot_faults_the_handle(string fault)
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create();
        handle.Accept(Ack());

        CurrentSignalState[] states = fault switch
        {
            "null state" => [null!],
            "unselected" => [State(Other)],
            "latest" => [State(latest: Signal(1, session: "gw-2"))],
            "last valid" => [State(lastValid: Signal(1, stream: Other))],
            "beyond boundary" => [State(latest: Signal(11))],
            "twice" => [State(), State()],
            _ => [],
        };
        handle.OnSnapshot(Chunk(10, states));
        handle.OnSnapshotComplete(Complete(10));

        AssertFaulted(handle, MoavSubscriptionException.ProtocolErrorCode);
        Assert.Null(handle.Snapshot);
        await Assert.ThrowsAsync<MoavSubscriptionException>(() => handle.Completion);
    }

    public static TheoryData<string> InvalidBatches => ["null", "session", "stream", "boundary", "value"];

    [Theory]
    [MemberData(nameof(InvalidBatches))]
    public async Task An_invalid_batch_faults_the_handle(string fault)
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(sink: true);
        handle.Accept(Ack());
        handle.OnSnapshot(Chunk(10, State()));
        handle.OnSnapshotComplete(Complete(10));
        harness.Delivered.Clear();

        var observation = fault switch
        {
            "null" => null!,
            "session" => Signal(11, session: "gw-2"),
            "stream" => Signal(11, stream: Other),
            "boundary" => Signal(10),
            _ => Signal(11) with { Value = null },
        };
        handle.OnBatch(Batch(1, observation));

        AssertFaulted(handle, MoavSubscriptionException.ProtocolErrorCode);
        Assert.Empty(harness.Delivered);
    }

    [Fact]
    public async Task A_batch_sequence_that_does_not_increase_is_discarded_and_a_jump_is_counted()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(sink: true);
        GoLive(handle);
        harness.Delivered.Clear();

        handle.OnBatch(Batch(1, Signal(1)));
        handle.OnBatch(Batch(1, Signal(2)));
        handle.OnBatch(Batch(4, Signal(3)));

        Assert.Equal(2, harness.Delivered.Count);
        Assert.Equal(1, handle.DiscardedEvents);
        Assert.Equal(1, handle.Discontinuities);
    }

    [Fact]
    public async Task A_gap_that_does_not_close_the_subscription_is_a_protocol_violation()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create();
        GoLive(handle);

        Assert.True(handle.OnGap(Gap(closed: false)));

        AssertFaulted(handle, MoavSubscriptionException.ProtocolErrorCode);
    }

    [Fact]
    public async Task A_terminal_handle_discards_events_and_refuses_further_transitions()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create();
        Assert.True(handle.Terminate(SubscriptionStatus.Closed, null));

        handle.OnBatch(Batch(1, Signal(1)));
        handle.OnSnapshot(Chunk(0, State()));
        handle.OnSnapshotComplete(Complete(0));
        handle.OnReports(Reports(1, Report(1)));
        Assert.False(handle.OnGap(Gap()));
        Assert.True(handle.Accept(Ack()));

        Assert.Equal(5, handle.DiscardedEvents);
        Assert.False(handle.Terminate(SubscriptionStatus.Faulted, new MoavConnectionException("late")));
        Assert.False(handle.Interrupt(new MoavConnectionException("late")));
        Assert.True(handle.IsTerminal);
        Assert.Null(handle.Failure);
        await handle.Completion;
        var closed = await Assert.ThrowsAsync<MoavSubscriptionException>(() => handle.SnapshotReady);
        Assert.Equal(MoavSubscriptionException.ClosedCode, closed.Code);
    }

    [Fact]
    public async Task An_interrupted_handle_waits_for_a_later_epoch_and_discards_meanwhile()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create();
        GoLive(handle);
        Assert.False(handle.Resume(1, "t"));
        var cause = new MoavConnectionException("lost");

        Assert.True(handle.Interrupt(cause));
        Assert.False(handle.Interrupt(cause));
        handle.OnBatch(Batch(1, Signal(1)));
        Assert.True(handle.Accept(Ack()));

        Assert.False(handle.Resume(0, "t"));
        var wire = handle.WireId;
        Assert.True(handle.Resume(1, "t2"));
        Assert.Equal(SubscriptionStatus.Recovering, handle.Status);
        Assert.NotEqual(wire, handle.WireId);
        Assert.Equal("t2", handle.TransportId);
        Assert.Null(handle.Failure);
        Assert.Null(handle.Snapshot);
        // An interruption reported for an older epoch is stale.
        Assert.False(handle.Interrupt(cause, throughEpoch: 0));
        Assert.Equal(SubscriptionStatus.Recovering, handle.Status);
    }

    [Fact]
    public async Task A_replacement_applies_from_the_next_revision()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(sink: true);
        var next = new SubscribeSignalsRequest("sub", [Level, Other]);
        Assert.Throws<InvalidOperationException>(() => handle.SetReplacement(next));
        GoLive(handle);
        Assert.Throws<InvalidOperationException>(() => handle.SetReplacement(next with { SubscriptionId = "x" }));
        handle.SetReplacement(next);

        // A gap closing the old revision while the update is in flight does not end the handle yet.
        Assert.True(handle.OnGap(Gap()));
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        Assert.False(handle.Accept(Ack(revision: 3)));

        Assert.True(handle.Accept(Ack(revision: 2)));
        Assert.Equal([Level, Other], handle.Streams);
        // Only the added stream needs a state: the retained one continues.
        handle.OnSnapshot(Chunk(0, State(Other)) with { SubscriptionRevision = 2 });
        handle.OnSnapshotComplete(Complete(0) with { SubscriptionRevision = 2 });
        handle.SetReplacement(null);

        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        Assert.Equal(2, handle.Ack.Revision);
    }

    [Fact]
    public async Task A_gap_of_an_abandoned_replacement_closes_the_handle()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create();
        GoLive(handle);
        handle.SetReplacement(new SubscribeSignalsRequest("sub", [Other]));
        handle.OnGap(Gap());

        handle.SetReplacement(null);

        AssertFaulted(handle, MoavSubscriptionException.DeliveryGapCode);
    }

    public static TheoryData<string, SubscriptionAck> Contradictions => new()
    {
        { "subscriptionId", Ack() with { SubscriptionId = "x" } },
        { "gatewaySessionId", Ack(session: "gw-2") },
        { "generation", Ack(generation: 2) },
        { "revision", Ack(revision: 2) },
        { "accepted", Ack(accepted: false) },
        { "vs none",Ack() with { Effective = null } },
        { "rejections", Ack() with { Rejections = [new StreamRejection(Level, "C", "d")] } },
    };

    [Theory]
    [MemberData(nameof(Contradictions))]
    public async Task A_result_that_differs_from_the_event_is_described(string expected, SubscriptionAck result)
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create();
        handle.Accept(Ack());

        var violation = await handle.ConfirmAsync(result, TimeSpan.FromSeconds(1), harness.Time, Ct);

        Assert.Contains(expected, violation!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Confirmation_waits_for_the_event_within_the_timeout()
    {
        await using var harness = new SubscriptionHarness();
        var silent = harness.Create();
        var violation = await silent.ConfirmAsync(Ack(), TimeSpan.FromSeconds(1), harness.Time, Ct);
        Assert.Contains("no SubscriptionAck", violation!, StringComparison.Ordinal);

        var ended = harness.Create();
        ended.Terminate(SubscriptionStatus.Closed, null);
        Assert.Null(await ended.ConfirmAsync(Ack(), TimeSpan.FromMinutes(1), harness.Time, Ct));

        var agreed = harness.Create();
        agreed.Accept(Ack());
        Assert.Null(await agreed.ConfirmAsync(Ack(), TimeSpan.FromMinutes(1), harness.Time, Ct));
    }

    [Fact]
    public async Task The_invocation_settles_and_the_registration_is_released_once()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create();
        Assert.True(handle.InvocationSettled.IsCompleted);
        handle.EndInvocation();
        handle.BeginInvocation();
        Assert.False(handle.InvocationSettled.IsCompleted);
        handle.EndInvocation();
        Assert.True(handle.InvocationSettled.IsCompleted);

        Assert.False(handle.TakeRegistration());
        handle.MarkPossiblyRegistered();
        Assert.True(handle.TakeRegistration());
        Assert.False(handle.TakeRegistration());
    }

    public static TheoryData<string> InvalidReportSnapshots => ["null state", "unselected", "twice", "stream", "session", "boundary"];

    [Theory]
    [MemberData(nameof(InvalidReportSnapshots))]
    public async Task An_invalid_report_snapshot_faults_the_handle(string fault)
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(reports: true);
        handle.Accept(Ack());
        CurrentReportState State(ReportObservation? latest = null, string id = "level") => new(SubscriptionHarness.Provider, null, id, latest);
        CurrentReportState[] states = fault switch
        {
            "null state" => [null!],
            "unselected" => [State(id: "other")],
            "twice" => [State(), State()],
            "stream" => [State(Report(1, id: "other"))],
            "session" => [State(Report(1, session: "gw-2"))],
            _ => [State(Report(11))],
        };

        handle.OnReports(new ReportSnapshotChunk(Session, 1, "sub", 1, 10, states));

        AssertFaulted(handle, MoavSubscriptionException.ProtocolErrorCode);
    }

    [Fact]
    public async Task A_report_handle_publishes_its_snapshot_and_batches()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(reports: true);
        IReportSubscription reports = handle;
        var chunk = new ReportSnapshotChunk(Session, 1, "sub", 1, 10, [new CurrentReportState(SubscriptionHarness.Provider, null, "level", Report(3))]);
        handle.OnReports(chunk);
        handle.OnReports(Reports(1, Report(11)));
        handle.Accept(Ack());
        handle.OnReports(chunk with { Generation = 2 });
        handle.OnReports(chunk with { BoundarySequence = 11 });
        // The report states held before the acknowledgement cover the selection.
        Assert.Equal(SubscriptionStatus.Initializing, handle.Status);
        handle.OnSnapshotComplete(Complete(10));
        handle.OnReports(chunk);
        handle.OnReports(Reports(1, Report(11)) with { Generation = 2 });
        handle.OnReports(Reports(1, Report(11)));
        handle.OnReports(Reports(1, Report(12)));

        Assert.Equal(10, reports.Snapshot!.BoundarySequence);
        Assert.Equal(new ReportKey(SubscriptionHarness.Provider, null, "level"), Assert.Single(reports.Streams));
        Assert.Equal("sub", reports.Ack.SubscriptionId);
        handle.Terminate(SubscriptionStatus.Closed, null);
        var batches = await reports.ReadAllAsync(Ct).ToListAsync(Ct);
        Assert.Equal(11, Assert.Single(Assert.Single(batches).Observations).IngestionSequence);
    }

    public static TheoryData<string> InvalidReportBatches => ["null", "session", "boundary", "stream"];

    [Theory]
    [MemberData(nameof(InvalidReportBatches))]
    public async Task An_invalid_report_batch_faults_the_handle(string fault)
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(snapshot: false, reports: true);
        handle.Accept(Ack());
        var observation = fault switch
        {
            "null" => null!,
            "session" => Report(1, session: "gw-2"),
            "stream" => Report(1, id: "other"),
            _ => Report(1),
        };
        var batch = Reports(1, observation);
        if (fault == "boundary")
        {
            handle = harness.Create(reports: true);
            handle.Accept(Ack());
            handle.OnSnapshot(Chunk(10, State()));
            handle.OnSnapshotComplete(Complete(10));
        }

        handle.OnReports(batch);

        AssertFaulted(handle, MoavSubscriptionException.ProtocolErrorCode);
    }

    [Fact]
    public async Task A_full_buffer_faults_a_report_handle()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(snapshot: false, reports: true, capacity: 1);
        handle.Accept(Ack());

        handle.OnReports(Reports(1, Report(1)));
        handle.OnReports(Reports(2, Report(2)));

        AssertFaulted(handle, MoavSubscriptionException.BufferOverflowCode);
    }

    [Fact]
    public async Task A_full_buffer_drops_the_oldest_batch_when_asked_to()
    {
        await using var harness = new SubscriptionHarness();
        var handle = harness.Create(snapshot: false, capacity: 1, policy: SubscriptionOverflowPolicy.DropOldest);
        handle.Accept(Ack());

        handle.OnBatch(Batch(1, Signal(1)));
        handle.OnBatch(Batch(2, Signal(2)));
        handle.Terminate(SubscriptionStatus.Closed, null);

        var batches = await handle.ReadAllAsync(Ct).ToListAsync(Ct);
        Assert.Equal(2, Assert.Single(batches).BatchSequence);
        Assert.Equal(1, handle.DroppedBatches);
    }
}
