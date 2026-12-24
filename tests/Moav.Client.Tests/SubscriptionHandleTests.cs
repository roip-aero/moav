using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Time.Testing;
using Moav.Client.Internal;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

/// <summary>
/// Event ordering and envelope validation on one handle, independent of the gateway: the target contract sends SubscriptionAck,
/// then Snapshot*, SnapshotComplete and SignalBatch; earlier gateways send the snapshot before the invocation result. Either
/// way nothing is lost or applied twice, and envelopes that do not match the accepted acknowledgement are discarded and counted.
/// </summary>
public sealed class SubscriptionHandleTests : IAsyncLifetime
{
    private const string Session = "gw-000000000001";
    private static readonly StreamKey Level = new("demo.uav-a", "unit-a", "a.level");
    private static readonly StreamKey Other = new("demo.uav-a", "unit-a2", "a.level");

    private readonly CommunicationClient client = new(new CommunicationClientOptions { BaseAddress = new Uri("http://gateway.test/") });
    private readonly HubConnection connection = new HubConnectionBuilder().WithUrl(new Uri("http://gateway.test/hubs/v1/communication")).Build();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await connection.DisposeAsync();
        await client.DisposeAsync();
    }

    [Theory]
    [InlineData("latest", "value")]
    [InlineData("lastValid", "value")]
    [InlineData("batch", "value")]
    [InlineData("latest", "session")]
    [InlineData("latest", "sequence")]
    [InlineData("latest", "stream")]
    [InlineData("lastValid", "session")]
    [InlineData("lastValid", "sequence")]
    [InlineData("lastValid", "stream")]
    [InlineData("batch", "session")]
    [InlineData("batch", "sequence")]
    [InlineData("batch", "stream")]
    public async Task An_invalid_nested_observation_faults_the_subscription(string location, string field)
    {
        var handle = Create(includeSnapshot: true);
        handle.Accept(Ack(7));
        var live = location == "batch";
        var sequence = live ? 11 : 10;
        var observation = Observation(field == "stream" ? Other : Level) with
        {
            Value = field == "value" ? null : JsonSerializer.SerializeToElement(1),
            GatewaySessionId = field == "session" ? "gw-other" : Session,
            IngestionSequence = field == "sequence" ? (live ? 10 : 11) : sequence,
        };
        if (live)
        {
            handle.OnSnapshot(Chunk(7, 10));
            handle.OnSnapshotComplete(Complete(7, 10));
            handle.OnBatch(Batch(7, 1) with { Observations = [Observation(Level), observation] });
        }
        else
        {
            var state = location == "latest" ? State(Level) with { Latest = observation } : State(Level) with { LastValid = observation };
            handle.OnSnapshot(Chunk(7, 10) with { States = [state] });
            handle.OnSnapshotComplete(Complete(7, 10));
            Assert.Null(handle.Snapshot);
        }

        Assert.Equal(SubscriptionStatus.Faulted, handle.Status);
        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => handle.Completion);
        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
        Assert.NotNull(handle.Cleanup);
    }

    [Fact]
    public async Task Ack_event_snapshot_and_batches_drive_the_handle_and_the_invocation_result_only_confirms()
    {
        var handle = Create(includeSnapshot: true, Level, Other);
        Assert.Equal(SubscriptionStatus.Pending, handle.Status);

        Assert.True(handle.Accept(Ack(generation: 7)));
        Assert.Equal(SubscriptionStatus.Initializing, handle.Status);
        handle.OnSnapshot(Chunk(7, 10, Level));
        handle.OnSnapshot(Chunk(7, 10, Other));
        handle.OnSnapshotComplete(Complete(7, 10));
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        handle.OnBatch(Batch(7, 1));
        Assert.True(handle.Accept(Ack(generation: 7)));

        var snapshot = await handle.SnapshotReady.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Same(snapshot, handle.Snapshot);
        Assert.Equal(2, snapshot!.States.Count);
        Assert.Equal(10, snapshot.BoundarySequence);
        Assert.Equal([1L], await DrainAsync(handle));
        Assert.Equal(0, handle.DiscardedEvents);
        Assert.Null(await handle.ConfirmAsync(Ack(generation: 7), TimeSpan.Zero, TimeProvider.System, Ct));

        // Equal by value, not by reference.
        var copy = Ack(generation: 7) with { Effective = Ack(generation: 7).Effective! with { }, Rejections = [] };
        Assert.Null(await handle.ConfirmAsync(copy, TimeSpan.Zero, TimeProvider.System, Ct));
    }

    [Fact]
    public async Task An_acknowledgement_event_that_follows_the_invocation_result_is_awaited()
    {
        var handle = Create(includeSnapshot: false);

        var confirm = handle.ConfirmAsync(Ack(generation: 7), TimeSpan.FromSeconds(30), TimeProvider.System, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(50), Ct);
        Assert.False(confirm.IsCompleted);
        Assert.Equal(SubscriptionStatus.Pending, handle.Status);
        handle.Accept(Ack(generation: 7));

        Assert.Null(await confirm.WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
    }

    [Fact]
    public async Task A_missing_acknowledgement_event_is_a_protocol_violation_at_the_request_deadline()
    {
        var clock = new FakeTimeProvider();
        var handle = Create(includeSnapshot: false);

        var confirm = handle.ConfirmAsync(Ack(generation: 7), TimeSpan.FromSeconds(30), clock, Ct);
        clock.Advance(TimeSpan.FromSeconds(29));
        await Task.Delay(TimeSpan.FromMilliseconds(20), Ct);
        Assert.False(confirm.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));

        var violation = await confirm.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Contains("no SubscriptionAck event", violation, StringComparison.Ordinal);
        Assert.Equal(SubscriptionStatus.Pending, handle.Status);
    }

    [Theory]
    [InlineData("subscriptionId")]
    [InlineData("gatewaySessionId")]
    [InlineData("generation")]
    [InlineData("revision")]
    [InlineData("accepted")]
    [InlineData("effective")]
    [InlineData("rejections")]
    public async Task An_acknowledgement_event_that_contradicts_the_result_is_a_protocol_violation(string field)
    {
        var handle = Create(includeSnapshot: false);
        handle.Accept(Ack(generation: 7));
        var result = field switch
        {
            "subscriptionId" => Ack(generation: 7) with { SubscriptionId = "other" },
            "gatewaySessionId" => Ack(generation: 7) with { GatewaySessionId = "gw-other" },
            "generation" => Ack(generation: 8),
            "revision" => Ack(generation: 7) with { Revision = 2 },
            "effective" => Ack(generation: 7) with { Effective = new EffectiveDelivery(DeliveryMode.Latest, 100, QualityPolicy.AllObservations, true) },
            "rejections" => Ack(generation: 7) with { Rejections = [new StreamRejection(Other, "UNKNOWN_SIGNAL", "x")] },
            _ => Ack(generation: 7) with { Accepted = false },
        };

        var violation = await handle.ConfirmAsync(result, TimeSpan.FromSeconds(30), TimeProvider.System, Ct);

        Assert.NotNull(violation);
        Assert.Contains(field, violation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rejecting_acknowledgement_event_contradicts_an_accepted_result()
    {
        var handle = Create(includeSnapshot: false);

        Assert.False(handle.Accept(Ack(generation: 7) with { Accepted = false }));
        var violation = await handle.ConfirmAsync(Ack(generation: 7), TimeSpan.FromSeconds(30), TimeProvider.System, Ct);

        Assert.Contains("accepted", violation, StringComparison.Ordinal);
        Assert.Equal(SubscriptionStatus.Pending, handle.Status);
    }

    [Fact]
    public async Task A_snapshot_state_for_an_unselected_stream_faults_the_handle_with_a_protocol_error()
    {
        var handle = Create(includeSnapshot: true);
        handle.Accept(Ack(generation: 7));

        handle.OnSnapshot(Chunk(7, 10, Other));

        await AssertProtocolErrorAsync(handle, "not selected");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_null_snapshot_state_faults_even_after_all_states_arrive(bool completeSelection)
    {
        var handle = Create(includeSnapshot: true);
        handle.Accept(Ack(7));
        if (completeSelection)
        {
            handle.OnSnapshot(Chunk(7, 10));
        }

        handle.OnSnapshot(Chunk(7, 10) with { States = [null!] });
        await AssertProtocolErrorAsync(handle, "null state");
    }

    [Fact]
    public async Task A_duplicate_snapshot_state_faults_the_handle_with_a_protocol_error()
    {
        var handle = Create(includeSnapshot: true);
        handle.Accept(Ack(generation: 7));

        handle.OnSnapshot(Chunk(7, 10));
        handle.OnSnapshot(Chunk(7, 10));
        handle.OnSnapshotComplete(Complete(7, 10));

        await AssertProtocolErrorAsync(handle, "more than one state");
    }

    [Fact]
    public async Task A_snapshot_missing_a_selected_stream_faults_the_handle_with_a_protocol_error()
    {
        var handle = Create(includeSnapshot: true, Level, Other);

        // Held before the acknowledgement, validated when it arrives.
        handle.OnSnapshot(Chunk(7, 10, Level));
        handle.OnSnapshotComplete(Complete(7, 10));
        handle.Accept(Ack(generation: 7));

        await AssertProtocolErrorAsync(handle, "has no state for");
        Assert.Null(handle.Snapshot);
    }

    [Fact]
    public async Task Duplicate_selected_streams_need_one_state_and_absent_states_count()
    {
        var handle = Create(includeSnapshot: true, Level, Level);
        handle.Accept(Ack(generation: 7));

        handle.OnSnapshot(Chunk(7, 10, Level));
        handle.OnSnapshotComplete(Complete(7, 10));

        var snapshot = await handle.SnapshotReady.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Null(Assert.Single(snapshot!.States).Latest);
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
    }

    [Fact]
    public async Task Events_before_the_acknowledgement_are_held_then_validated()
    {
        var handle = Create(includeSnapshot: true);

        handle.OnSnapshot(Chunk(7, 10));
        handle.OnSnapshot(Chunk(6, 10));
        handle.OnSnapshotComplete(Complete(7, 10));
        handle.OnBatch(Batch(7, 1));
        Assert.Equal(SubscriptionStatus.Pending, handle.Status);
        handle.Accept(Ack(generation: 7));
        handle.OnBatch(Batch(7, 2));

        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        Assert.Single(handle.Snapshot!.States);
        Assert.Equal(1, handle.DiscardedEvents);
        Assert.Equal([1L, 2L], await DrainAsync(handle));
    }

    [Fact]
    public async Task Envelopes_that_do_not_match_the_accepted_acknowledgement_are_discarded_and_counted()
    {
        var handle = Create(includeSnapshot: true);
        handle.Accept(Ack(generation: 7));

        handle.OnSnapshot(Chunk(7, 10));
        handle.OnSnapshot(Chunk(7, 11));                                        // different boundary
        handle.OnSnapshot(Chunk(7, 10) with { GatewaySessionId = "gw-other" }); // other gateway session
        handle.OnSnapshot(Chunk(7, 10) with { SubscriptionRevision = 2 });      // other revision
        handle.OnBatch(Batch(7, 1));                                            // before SnapshotComplete
        handle.OnSnapshotComplete(Complete(7, 11));                             // boundary differs from the chunks
        handle.OnSnapshotComplete(Complete(7, 10));
        handle.OnSnapshotComplete(Complete(7, 10));                             // repeated
        handle.OnBatch(Batch(7, 1));
        handle.OnBatch(Batch(8, 2));                                            // other generation
        handle.OnBatch(Batch(7, 2) with { SubscriptionId = "x" });              // other subscription
        handle.OnBatch(Batch(7, 1));                                            // repeated sequence
        handle.OnBatch(Batch(7, 4));
        Assert.False(handle.OnGap(new DeliveryGap("gw-other", 7, "s", 1, 4, 9, "queueOverflow", Closed: true)));
        Assert.False(handle.Accept(Ack(generation: 9)));                        // contradicting acknowledgement

        Assert.Equal(11, handle.DiscardedEvents);
        Assert.Equal(1, handle.Discontinuities);
        Assert.Equal(0, handle.DroppedBatches);
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        Assert.Single(handle.Snapshot!.States);
        Assert.Equal(0, handle.LostObservations);
        Assert.Equal([1L, 4L], await DrainAsync(handle));
    }

    [Fact]
    public void An_acknowledgement_for_another_subscription_is_refused()
    {
        var handle = Create(includeSnapshot: false);

        Assert.False(handle.Accept(Ack(generation: 3) with { SubscriptionId = "other" }));
        Assert.False(handle.Accept(Ack(generation: 3) with { Accepted = false }));

        Assert.Equal(SubscriptionStatus.Pending, handle.Status);
        Assert.Equal(2, handle.DiscardedEvents);
    }

    [Fact]
    public void A_live_only_subscription_has_no_snapshot()
    {
        var handle = Create(includeSnapshot: false);

        handle.Accept(Ack(generation: 3));

        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        Assert.True(handle.SnapshotReady.IsCompletedSuccessfully);
        Assert.Null(handle.Snapshot);
    }

    [Fact]
    public async Task A_non_closing_gap_is_counted_and_faults_the_handle()
    {
        var handle = Create(includeSnapshot: false);
        handle.Accept(Ack(generation: 3));

        Assert.False(handle.OnGap(new DeliveryGap(Session, 2, "s", 1, 4, 100, "queueOverflow", Closed: true)));
        handle.OnGap(new DeliveryGap(Session, 3, "s", 1, 4, 5, "queueOverflow", Closed: false));

        Assert.Equal(SubscriptionStatus.Faulted, handle.Status);
        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => handle.Completion);
        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
        Assert.Equal(5, handle.LostObservations);
        Assert.Equal(4, handle.LastDeliveryGap!.AfterBatchSequence);
        Assert.Equal(1, handle.DiscardedEvents);
    }

    [Fact]
    public async Task Reading_checks_cancellation_before_every_buffered_batch()
    {
        var handle = Create(includeSnapshot: false);
        handle.Accept(Ack(generation: 3));
        handle.OnBatch(Batch(3, 1));
        handle.OnBatch(Batch(3, 2));
        handle.OnBatch(Batch(3, 3));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await using var batches = handle.ReadAllAsync(cancel.Token).GetAsyncEnumerator(cancel.Token);
        Assert.True(await batches.MoveNextAsync());
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await batches.MoveNextAsync());
    }

    [Fact]
    public async Task Interruption_is_not_terminal_and_keeps_buffered_batches_readable()
    {
        var handle = Create(includeSnapshot: false);
        handle.Accept(Ack(generation: 3));
        handle.OnBatch(Batch(3, 1));
        var changes = 0;
        handle.StatusChanged += (_, _) => Interlocked.Increment(ref changes);

        Assert.True(handle.Interrupt(new MoavConnectionException("lost")));
        handle.OnBatch(Batch(3, 2));

        Assert.Equal(SubscriptionStatus.Interrupted, handle.Status);
        Assert.False(handle.Completion.IsCompleted);
        Assert.True(handle.Terminate(SubscriptionStatus.Closed, null));
        await handle.Completion.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal([1L], await DrainAsync(handle));
        Assert.Equal(1, handle.DiscardedEvents);
        await Eventually.TrueAsync(() => Volatile.Read(ref changes) == 2, "two status notifications");
    }

    [Theory]
    [InlineData("int32", "present", null)]
    [InlineData("int32", "present", "null")]
    [InlineData("int32", "absent", "null")]
    [InlineData("int32", "absent", "1")]
    [InlineData("int32", "null", null)]
    [InlineData("int32", "present", "\"1\"")]
    [InlineData("int32", "present", "2147483648")]
    [InlineData("uint32", "present", "-1")]
    [InlineData("int64", "present", "1")]
    [InlineData("int64", "present", "\"9223372036854775808\"")]
    [InlineData("uint64", "present", "1")]
    [InlineData("uint64", "present", "\"-1\"")]
    [InlineData("decimal", "present", "1.2")]
    [InlineData("decimal", "present", "\"1e2\"")]
    [InlineData("enum", "present", "\"other\"")]
    [InlineData("float32", "present", "1e50")]
    [InlineData("timestamp", "present", "\"yesterday\"")]
    [InlineData("int32", "null", "null", true)]
    [InlineData("int32", "absent", null, true)]
    [InlineData("uint64", "present", "\"18446744073709551615\"", true)]
    [InlineData("decimal", "present", "\"0.123456789012345678901234567890\"", true)]
    public async Task Current_values_match_availability_and_discovered_type(string kind, string availability, string? value, bool valid = false)
    {
        var descriptor = $$"""{"providerId":"p","id":"v","valueType":"{{kind}}","enumValues":["ok"],"categoryPath":[],"tags":[]}""";
        var property = value is null ? "" : ",\"value\":" + value;
        var observation = $$"""{"gatewaySessionId":"gw","providerId":"p","signalId":"v","availability":"{{availability}}","ingestionSequence":"1"{{property}}}""";
        var body = $$"""{"gatewaySessionId":"gw","items":[{"providerId":"p","signalId":"v","latest":{{observation}}}]}""";
        using var http = new HttpClient(new FakeHandler((_, attempt) => FakeHandler.Json(System.Net.HttpStatusCode.OK, attempt == 1 ? descriptor : body)));
        await using var sdk = new CommunicationClient(new CommunicationClientOptions { BaseAddress = new Uri("http://gateway.test/") }, http);
        await sdk.GetSignalAsync("v", "p", Ct);
        var query = sdk.QueryCurrentSignalsAsync([new StreamKey("p", null, "v")], Ct);
        if (valid)
        {
            Assert.Equal(value, (await query).Items.Single().Latest!.Value?.GetRawText());
        }
        else
        {
            var error = await Assert.ThrowsAsync<MoavValidationException>(() => query);
            Assert.Contains("declared type", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task UnreadLiveBatchSurvivesOverlappingBackfill()
    {
        using var http = RecoveryHttp();
        await using var sdk = new CommunicationClient(new() { BaseAddress = new Uri("http://gateway.test/") }, http);
        var handle = HistoricalHandle(sdk);
        handle.OnBatch(Batch(1, 1));

        await RestoreAsync(handle);

        Assert.True(handle.LastRecovery!.Complete);
        Assert.Equal([1L], await DrainAsync(handle));
    }

    private SignalSubscription HistoricalHandle(CommunicationClient sdk, bool reports = false)
    {
        var handle = new SignalSubscription(sdk, connection, 0,
            new("s", [Level], DeliveryMode.EveryObservation, IncludeSnapshot: false), 16, SubscriptionOverflowPolicy.DropOldest)
        {
            Reports = reports,
            Recovery = new(RecoveryMode.HistoricalBackfill, TimeSpan.FromMinutes(1), Checkpoint: new("store", "start"))
        };
        handle.Accept(Ack(1));
        return handle;
    }

    private static HttpClient RecoveryHttp(Action<HttpRequestMessage>? observe = null)
    {
        var now = DateTimeOffset.UnixEpoch;
        ReceiptRange range = new(now.AddMinutes(-1), now);
        HistoryPosition end = new("store", "end");
        HistoryAvailability coverage = new(end, 0, false, range, new(range, Continuity.Complete, [], [range]));
        var signal = Observation(Level);
        ReportObservation report = new(Level.ProviderId, Level.EntityId, signal.ReportId, "r", 1, null, null,
            Session, 11, signal.ObservationRef, null, now, JsonSerializer.SerializeToElement(new { level = 1 }), Validity.Valid, 0);
        RecoveryResult result = new(end, [new(end, report, [signal])], false);
        return new(new FakeHandler((request, _) =>
        {
            observe?.Invoke(request);
            return FakeHandler.Json(System.Net.HttpStatusCode.OK, request.Method == HttpMethod.Get
                ? JsonSerializer.Serialize(coverage, MoavJson.Options) : JsonSerializer.Serialize(result, MoavJson.Options));
        }));
    }

    private static async Task RestoreAsync(SignalSubscription handle)
    {
        Assert.True(handle.Interrupt(new IOException()));
        Assert.True(handle.Resume(1, "transport"));
        handle.Accept(Ack(2));
        handle.OnSnapshot(Chunk(2, 11));
        handle.OnSnapshotComplete(Complete(2, 11));
        await handle.BackfillAsync(new FakeTimeProvider(DateTimeOffset.UnixEpoch), TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task OutageLongerThanTheWindowIsIncomplete()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var http = RecoveryHttp();
        await using var sdk = new CommunicationClient(new() { BaseAddress = new Uri("http://gateway.test/"), TimeProvider = clock }, http);
        var handle = HistoricalHandle(sdk);
        Assert.True(handle.Interrupt(new IOException()));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(handle.Resume(1, "transport"));
        handle.Accept(Ack(2));
        handle.OnSnapshot(Chunk(2, 11));
        handle.OnSnapshotComplete(Complete(2, 11));

        await handle.BackfillAsync(clock, TimeSpan.FromSeconds(10), Ct);

        Assert.Equal("Recovery window exceeded", handle.LastRecovery!.Reason);
        Assert.Empty(await DrainAsync(handle));
    }

    [Fact]
    public async Task RecoveryRangeStartsAtTheLastDeliveredReceiptWhenTheClientClockIsAhead()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddSeconds(5));
        string? query = null;
        using var http = RecoveryHttp(request =>
        {
            if (request.Method == HttpMethod.Get) { query ??= Uri.UnescapeDataString(request.RequestUri!.Query); }
        });
        await using var sdk = new CommunicationClient(new() { BaseAddress = new Uri("http://gateway.test/"), TimeProvider = clock }, http);
        var handle = HistoricalHandle(sdk);
        handle.OnBatch(Batch(1, 1));
        Assert.True(handle.Interrupt(new IOException()));
        Assert.True(handle.Resume(1, "transport"));
        handle.Accept(Ack(2));
        handle.OnSnapshot(Chunk(2, 11));
        handle.OnSnapshotComplete(Complete(2, 11));

        await handle.BackfillAsync(clock, TimeSpan.FromSeconds(10), Ct);

        Assert.Contains("from=1970-01-01T00:00:00.0000000", query, StringComparison.Ordinal);
        handle.Terminate(SubscriptionStatus.Closed, null);
    }

    [Fact]
    public async Task CommitsOlderThanAnEvictedIdentityDoNotMakeRecoveryIncomplete()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var http = RecoveryHttp();
        await using var sdk = new CommunicationClient(new() { BaseAddress = new Uri("http://gateway.test/"), TimeProvider = clock }, http);
        var handle = HistoricalHandle(sdk);
        var sample = Observation(Level) with { ReceivedTimestamp = DateTimeOffset.UnixEpoch.AddSeconds(1) };
        for (var i = 1; i <= 1025; i++)
        {
            // obs-1 is evicted, and the identity evicted was received after the history commit.
            handle.OnBatch(Batch(1, i) with { Observations = [sample with { ObservationRef = $"live-{i}", IngestionSequence = i + 10 }] });
            Assert.Equal(i, (await handle.ReadAllAsync(Ct).FirstAsync(Ct)).BatchSequence);
        }

        await RestoreAsync(handle);

        Assert.True(handle.LastRecovery!.Complete, handle.LastRecovery.Reason);
        Assert.Empty(await DrainAsync(handle));
    }

    [Fact]
    public async Task BusyLiveIntervalCannotReplayEvictedIdentities()
    {
        using var http = RecoveryHttp();
        await using var sdk = new CommunicationClient(new() { BaseAddress = new Uri("http://gateway.test/") }, http);
        var handle = HistoricalHandle(sdk);
        var sample = Observation(Level);
        for (var i = 1; i <= 1025; i++)
        {
            handle.OnBatch(Batch(1, i) with { Observations = [sample with { ObservationRef = $"obs-{i}", IngestionSequence = i + 10 }] });
            Assert.Equal(i, (await handle.ReadAllAsync(Ct).FirstAsync(Ct)).BatchSequence);
        }

        await RestoreAsync(handle);

        Assert.Empty(await DrainAsync(handle));
        Assert.False(handle.LastRecovery!.Complete);
        Assert.Equal(0, handle.DroppedBatches);
    }

    [Fact]
    public async Task MissingReportBatchDuringBackfillPreventsCompleteRecovery()
    {
        using var http = RecoveryHttp();
        await using var sdk = new CommunicationClient(new() { BaseAddress = new Uri("http://gateway.test/") }, http);
        var handle = HistoricalHandle(sdk, reports: true);
        Assert.True(handle.Interrupt(new IOException()));
        Assert.True(handle.Resume(1, "transport"));
        handle.Accept(Ack(2));
        handle.OnReports(new ReportSnapshotChunk(Session, 2, "s", 1, 11, [new(Level.ProviderId, Level.EntityId, Level.Id, null)]));
        handle.OnSnapshotComplete(Complete(2, 11));
        foreach (var sequence in new[] { 1, 3 })
        {
            ReportObservation report = new(Level.ProviderId, Level.EntityId, Level.Id, "r", 1, null, null,
                Session, 11 + sequence, $"parent-{sequence}", null, DateTimeOffset.UnixEpoch,
                JsonSerializer.SerializeToElement(new { level = sequence }), Validity.Valid, 0);
            handle.OnReports(new ReportBatch(Session, 2, "s", 1, sequence, [report]));
        }

        await handle.BackfillAsync(new FakeTimeProvider(DateTimeOffset.UnixEpoch), TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(1, handle.Discontinuities);
        Assert.False(handle.LastRecovery!.Complete);
        handle.Terminate(SubscriptionStatus.Closed, null);
    }

    private SignalSubscription Create(bool includeSnapshot, params StreamKey[] streams) =>
        new(client, connection, 0, new SubscribeSignalsRequest("s", streams.Length == 0 ? [Level] : streams, DeliveryMode.EveryObservation, IncludeSnapshot: includeSnapshot), 16, SubscriptionOverflowPolicy.DropOldest);

    private static async Task AssertProtocolErrorAsync(SignalSubscription handle, string reason)
    {
        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => handle.Completion.WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.Equal(SubscriptionStatus.Faulted, handle.Status);
        await Assert.ThrowsAsync<MoavSubscriptionException>(() => handle.SnapshotReady);
    }

    private static SubscriptionAck Ack(long generation) =>
        new(Session, generation, "s", 1, true, new EffectiveDelivery(DeliveryMode.EveryObservation, null, QualityPolicy.AllObservations, true), []);

    private static SnapshotChunk Chunk(long generation, long boundary, StreamKey? stream = null) => new(Session, generation, "s", 1, boundary, [State(stream ?? Level)]);

    private static SnapshotComplete Complete(long generation, long boundary) => new(Session, generation, "s", 1, boundary);

    private static CurrentSignalState State(StreamKey stream) =>
        new(stream.ProviderId, stream.EntityId, stream.Id, null, null, Freshness.NeverReceived, DateTimeOffset.UnixEpoch);

    private static SignalBatch Batch(long generation, long sequence, StreamKey? stream = null) =>
        new(Session, generation, "s", 1, sequence, [Observation(stream ?? Level)]);

    private static SignalObservation Observation(StreamKey stream)
    {
        using var value = JsonDocument.Parse("1");
        return new SignalObservation(
            stream.ProviderId, stream.EntityId, stream.Id, "a.overview", "obs-1", "demo-a-r1", Session, 11, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, value.RootElement.Clone(),
            Availability.Present, Validity.Valid, ObservationFlags.SourceTimeUnavailable);
    }

    private static async Task<List<long>> DrainAsync(SignalSubscription handle)
    {
        if (!handle.IsTerminal)
        {
            handle.Terminate(SubscriptionStatus.Closed, null);
        }

        return await handle.ReadAllAsync(Ct).Select(b => b.BatchSequence).ToListAsync(Ct).AsTask().WaitAsync(KestrelGateway.HangGuard, Ct);
    }
}
