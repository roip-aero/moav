using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Gateway.Tests;

public sealed class HubTests(ProviderGatewayFactory factory) : IClassFixture<ProviderGatewayFactory>, IAsyncLifetime
{
    private const string ProviderA = "demo.uav-a";
    private static readonly StreamKey LevelA = new(ProviderA, "unit-a", "a.level");
    private static readonly StreamKey LevelA2 = new(ProviderA, "unit-a2", "a.level");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await factory.WaitUntilReadyAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Reports_keep_their_connection_identity_and_snapshot_only_additions()
    {
        await using var connection = factory.CreateHubConnection();
        var events = new HubRecorder(connection, reports: true);
        await connection.StartAsync(Ct);
        var key = new ReportKey(ProviderA, "unit-a", "a.overview");
        var ack = await connection.InvokeAsync<ReportSubscriptionAck>(HubNames.SubscribeReports, new SubscribeReportsRequest("r", [key]), Ct);
        Assert.Equal(factory.Runtime.GatewaySessionId, ack.GatewaySessionId);
        Assert.Equal(new EffectiveDelivery(DeliveryMode.EveryObservation, null, QualityPolicy.AllObservations, true), ack.Effective);
        Assert.Equal(1, ack.Revision);
        Assert.Equivalent(ack, await events.NextAsync<ReportSubscriptionAck>("r"));
        Assert.Equal("unit-a", Assert.Single((await events.NextAsync<ReportSnapshotChunk>("r")).States).EntityId);
        var complete = await events.NextAsync<SnapshotComplete>("r");
        Assert.Equal(ack.Generation, complete.Generation);
        var rejected = await connection.InvokeAsync<ReportSubscriptionAck>(HubNames.UpdateReportSubscription,
            new UpdateReportSubscriptionRequest("r", [key with { ReportId = "unknown" }]), Ct);
        Assert.False(rejected.Accepted);
        Assert.Single(rejected.Rejections);
        Assert.Equal(1, (await events.NextAsync<ReportBatch>("r")).SubscriptionRevision);

        var updated = await connection.InvokeAsync<ReportSubscriptionAck>(HubNames.UpdateReportSubscription,
            new UpdateReportSubscriptionRequest("r", [key, key with { EntityId = "unit-a2" }], DeliveryMode.Latest, 1), Ct);
        Assert.Equal(ack.Generation, updated.Generation);
        Assert.Equal(ack.GatewaySessionId, updated.GatewaySessionId);
        Assert.Equal(2, updated.Revision);
        Assert.Equal(10, updated.Effective!.IntervalMs);
        object next;
        while ((next = await events.NextAnyAsync("r")) is ReportBatch old)
        {
            Assert.Equal(1, old.SubscriptionRevision);
        }
        if (next is DeliveryGap gap)
        {
            Assert.Equal(1, gap.SubscriptionRevision);
            Assert.True(gap.Lost > 0);
            Assert.True(gap.Closed);
            next = await events.NextAnyAsync("r");
        }
        Assert.Equivalent(updated, Assert.IsType<ReportSubscriptionAck>(next));
        Assert.Equal("unit-a2", Assert.Single((await events.NextAsync<ReportSnapshotChunk>("r")).States).EntityId);
        Assert.Equal(2, (await events.NextAsync<SnapshotComplete>("r")).SubscriptionRevision);
        var batch = await events.NextAsync<ReportBatch>("r");
        Assert.Equal(2, batch.SubscriptionRevision);
        Assert.Equal(updated.Generation, batch.Generation);
        Assert.Equal(updated.GatewaySessionId, batch.GatewaySessionId);
    }

    [Fact]
    public async Task An_observation_from_provider_a_reaches_a_subscriber_with_the_values_rest_reports()
    {
        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);

        var ack = await SubscribeAsync(connection, new SubscribeSignalsRequest("live-1", [LevelA], DeliveryMode.EveryObservation, IncludeSnapshot: true));
        Assert.True(ack.Accepted);
        Assert.Equal(factory.Runtime.GatewaySessionId, ack.GatewaySessionId);
        Assert.True(ack.Generation > 0);
        Assert.Equal(1, ack.Revision);
        Assert.Empty(ack.Rejections);
        Assert.Equal(new EffectiveDelivery(DeliveryMode.EveryObservation, null, QualityPolicy.AllObservations, true), ack.Effective);

        // The SubscriptionAck event first (same payload as the result), then Snapshot and SnapshotComplete at one boundary.
        var ackEvent = await recorder.NextAsync<SubscriptionAck>("live-1");
        Assert.Equal(ack.SubscriptionId, ackEvent.SubscriptionId);
        Assert.Equal(ack.Generation, ackEvent.Generation);
        Assert.Equal(ack.Effective, ackEvent.Effective);
        var chunk = await recorder.NextAsync<SnapshotChunk>("live-1");
        var state = Assert.Single(chunk.States);
        Assert.Equal((LevelA.ProviderId, LevelA.EntityId, LevelA.Id), (state.ProviderId, state.EntityId, state.SignalId));
        Assert.Equal(ack.Generation, chunk.Generation);
        var complete = await recorder.NextAsync<SnapshotComplete>("live-1");
        Assert.Equal(chunk.BoundarySequence, complete.BoundarySequence);
        if (state.Latest is { } snapshotLatest)
        {
            Assert.True(snapshotLatest.IngestionSequence <= complete.BoundarySequence);
        }

        // Live batches follow, numbered from 1, containing only observations admitted after the boundary.
        var batch = await recorder.NextAsync<SignalBatch>("live-1");
        Assert.Equal(1, batch.BatchSequence);
        Assert.Equal(ack.Generation, batch.Generation);
        Assert.Equal(1, batch.SubscriptionRevision);
        Assert.All(batch.Observations, o => Assert.True(o.IngestionSequence > complete.BoundarySequence));

        // Anchor on what REST reports now. It was admitted after the boundary, so EveryObservation must deliver it.
        var current = await QueryCurrentAsync(LevelA);
        var expected = current.Latest;
        Assert.NotNull(expected);
        Assert.True(expected.IngestionSequence > complete.BoundarySequence);

        var nextSequence = 2L;
        var delivered = batch.Observations.FirstOrDefault(o => o.ObservationRef == expected.ObservationRef);
        while (delivered is null)
        {
            batch = await recorder.NextAsync<SignalBatch>("live-1");
            Assert.Equal(nextSequence++, batch.BatchSequence);
            delivered = batch.Observations.FirstOrDefault(o => o.ObservationRef == expected.ObservationRef);
        }

        Assert.Equal(ProviderA, delivered.ProviderId);
        Assert.Equal("unit-a", delivered.EntityId);
        Assert.Equal("a.level", delivered.SignalId);
        Assert.NotNull(delivered.SourceTimestamp);
        Assert.Equal(expected.SourceTimestamp, delivered.SourceTimestamp);
        Assert.Equal(expected.ReceivedTimestamp, delivered.ReceivedTimestamp);
        Assert.Equal(expected.IngestionSequence, delivered.IngestionSequence);
        Assert.NotNull(delivered.Value);
        Assert.True(JsonElement.DeepEquals(expected.Value!.Value, delivered.Value.Value), $"{expected.Value} != {delivered.Value}");
        Assert.Equal(factory.Runtime.GatewaySessionId, delivered.GatewaySessionId);

        // Batch numbering keeps increasing by one.
        var following = await recorder.NextAsync<SignalBatch>("live-1");
        Assert.Equal(batch.BatchSequence + 1, following.BatchSequence);
    }

    [Fact]
    public async Task Events_follow_ack_snapshot_complete_batch_order()
    {
        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);

        var ack = await SubscribeAsync(connection, new SubscribeSignalsRequest("order", [LevelA, LevelA2], DeliveryMode.EveryObservation, IncludeSnapshot: true));

        Assert.True(ack.Accepted);
        Assert.IsType<SubscriptionAck>(await recorder.NextAnyAsync("order"));
        Assert.IsType<SnapshotChunk>(await recorder.NextAnyAsync("order"));
        Assert.IsType<SnapshotComplete>(await recorder.NextAnyAsync("order"));
        Assert.Equal(1, Assert.IsType<SignalBatch>(await recorder.NextAnyAsync("order")).BatchSequence);
    }

    [Fact]
    public async Task Without_a_snapshot_the_first_event_is_a_live_batch()
    {
        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);

        var ack = await SubscribeAsync(connection, new SubscribeSignalsRequest("live-only", [LevelA2], DeliveryMode.EveryObservation, IncludeSnapshot: false));

        Assert.True(ack.Accepted);
        await recorder.NextAsync<SubscriptionAck>("live-only");
        var batch = await recorder.NextAsync<SignalBatch>("live-only");
        Assert.Equal(1, batch.BatchSequence);
        Assert.All(batch.Observations, o => Assert.Equal("unit-a2", o.EntityId));
    }

    [Fact]
    public async Task Invalid_streams_are_rejected_atomically_with_every_reason()
    {
        await using var connection = factory.CreateHubConnection();
        await connection.StartAsync(Ct);
        StreamKey unknown = new(ProviderA, "unit-a", "a.missing");
        StreamKey ambiguous = new(ProviderA, null, "a.level");

        var ack = await SubscribeAsync(connection, new SubscribeSignalsRequest("mixed", [LevelA, unknown, ambiguous]));

        Assert.False(ack.Accepted);
        Assert.Null(ack.Effective);
        Assert.Equal("mixed", ack.SubscriptionId);
        Assert.Equal(
            [(unknown, ErrorCodes.UnknownStream), (ambiguous, ErrorCodes.AmbiguousTarget)],
            ack.Rejections.Select(r => (r.Stream, r.Code)));

        // Nothing was registered: the ID is free and releasing it reports nothing to release.
        Assert.False(await connection.InvokeAsync<bool>(HubNames.Unsubscribe, "mixed", Ct));
        var retry = await SubscribeAsync(connection, new SubscribeSignalsRequest("mixed", [LevelA], IncludeSnapshot: false));
        Assert.True(retry.Accepted);
        Assert.True(await connection.InvokeAsync<bool>(HubNames.Unsubscribe, "mixed", Ct));
    }

    [Fact]
    public async Task A_duplicate_subscription_id_is_rejected()
    {
        await using var connection = factory.CreateHubConnection();
        await connection.StartAsync(Ct);
        var request = new SubscribeSignalsRequest("dup", [LevelA], IncludeSnapshot: false);
        Assert.True((await SubscribeAsync(connection, request)).Accepted);

        var error = await Assert.ThrowsAsync<HubException>(() => SubscribeAsync(connection, request with { Streams = [LevelA2] }));

        Assert.Contains(ErrorCodes.DuplicateSubscription + ":", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Request_level_problems_are_reported_with_their_code()
    {
        await using var connection = factory.CreateHubConnection();
        await connection.StartAsync(Ct);

        var empty = await Assert.ThrowsAsync<HubException>(() => SubscribeAsync(connection, new SubscribeSignalsRequest("empty", [])));
        Assert.Contains(ErrorCodes.ValidationFailed + ":", empty.Message, StringComparison.Ordinal);

        var tooMany = Enumerable.Range(0, 501).Select(i => new StreamKey(ProviderA, $"unit-{i}", "a.level")).ToList();
        var limit = await Assert.ThrowsAsync<HubException>(() => SubscribeAsync(connection, new SubscribeSignalsRequest("big", tooMany)));
        Assert.Contains(ErrorCodes.LimitExceeded + ":", limit.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_maximal_selection_is_answered_without_closing_the_connection()
    {
        await using var connection = factory.CreateHubConnection();
        await connection.StartAsync(Ct);

        // 500 streams with 256-character identifiers: far above SignalR's default 32 KiB message limit.
        static string Id(string prefix, int i) => (prefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-").PadRight(256, 'x');
        var maximal = Enumerable.Range(0, 500).Select(i => new StreamKey("p." + Id("p", i)[2..], Id("e", i), "s." + Id("s", i)[2..])).ToList();
        Assert.All(maximal, k => Assert.Equal(256, k.ProviderId.Length));

        var ack = await SubscribeAsync(connection, new SubscribeSignalsRequest("max", maximal, IncludeSnapshot: false));
        Assert.False(ack.Accepted);
        Assert.Equal(500, ack.Rejections.Count);
        Assert.Equal(HubConnectionState.Connected, connection.State);

        var tooMany = await Assert.ThrowsAsync<HubException>(() => SubscribeAsync(connection, new SubscribeSignalsRequest("max", [.. maximal, new StreamKey(ProviderA, "unit-a", "a.level")])));
        Assert.Contains(ErrorCodes.LimitExceeded + ":", tooMany.Message, StringComparison.Ordinal);
        Assert.Equal(HubConnectionState.Connected, connection.State);

        Assert.True((await SubscribeAsync(connection, new SubscribeSignalsRequest("ok", [LevelA], IncludeSnapshot: false))).Accepted);
    }

    [Fact]
    public async Task Latest_delivery_coalesces_to_at_most_one_observation_per_stream_per_batch()
    {
        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);

        var ack = await SubscribeAsync(connection, new SubscribeSignalsRequest("latest", [LevelA, LevelA2], DeliveryMode.Latest, IntervalMs: 400, IncludeSnapshot: false));
        Assert.Equal(400, ack.Effective!.IntervalMs);
        await recorder.NextAsync<SubscriptionAck>("latest");

        var sequencesOfA = new List<long>();
        for (var expectedSequence = 1L; expectedSequence <= 3; expectedSequence++)
        {
            var batch = await recorder.NextAsync<SignalBatch>("latest");
            Assert.Equal(expectedSequence, batch.BatchSequence);
            var keys = batch.Observations.Select(o => new StreamKey(o.ProviderId, o.EntityId, o.SignalId)).ToList();
            Assert.Equal(keys.Count, keys.Distinct().Count());
            sequencesOfA.AddRange(batch.Observations.Where(o => o.EntityId == "unit-a").Select(o => o.IngestionSequence));
        }

        // The provider produces every 50 ms, so a 400 ms window coalesces several occurrences of each stream: consecutive
        // deliveries of one stream skip intermediate admissions.
        Assert.Contains(sequencesOfA.Zip(sequencesOfA.Skip(1), (a, b) => b - a), gap => gap > 2);
    }

    [Fact]
    public async Task Each_connection_gets_its_own_generation()
    {
        await using var first = factory.CreateHubConnection();
        await using var second = factory.CreateHubConnection();
        await first.StartAsync(Ct);
        await second.StartAsync(Ct);

        var a = await SubscribeAsync(first, new SubscribeSignalsRequest("g", [LevelA], IncludeSnapshot: false));
        var b = await SubscribeAsync(second, new SubscribeSignalsRequest("g", [LevelA], IncludeSnapshot: false));

        Assert.True(a.Accepted && b.Accepted);
        Assert.NotEqual(a.Generation, b.Generation);
        var key = new ReportKey(ProviderA, "unit-a", "a.overview");
        var request = new SubscribeReportsRequest("g", [key], IncludeSnapshot: false);
        var duplicate = await Assert.ThrowsAsync<HubException>(() => first.InvokeAsync<ReportSubscriptionAck>(HubNames.SubscribeReports, request, Ct));
        Assert.Contains(ErrorCodes.DuplicateSubscription, duplicate.Message, StringComparison.Ordinal);
        Assert.True(await first.InvokeAsync<bool>(HubNames.Unsubscribe, "g", Ct));
        var report = await first.InvokeAsync<ReportSubscriptionAck>(HubNames.SubscribeReports, request, Ct);
        Assert.Equal(a.Generation, report.Generation);
        Assert.Equal(a.GatewaySessionId, report.GatewaySessionId);
        Assert.True(await second.InvokeAsync<bool>(HubNames.Unsubscribe, "g", Ct));
        Assert.All([a.Generation, b.Generation], generation => Assert.True(generation > 0));
    }

    private static Task<SubscriptionAck> SubscribeAsync(HubConnection connection, SubscribeSignalsRequest request) =>
        connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals, request, Ct).WaitAsync(ProviderGatewayFactory.HangGuard, Ct);

    private async Task<CurrentSignalState> QueryCurrentAsync(StreamKey stream)
    {
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), new CurrentSignalsQuery([stream]), MoavJson.Options, Ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<CurrentSignalsResult>(MoavJson.Options, Ct);
        return Assert.Single(result!.Items);
    }
}
