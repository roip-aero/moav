using System.Text.Json;
using Moav.Contracts.Errors;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

/// <summary>Live subscriptions through the SDK against the real gateway with provider A.</summary>
public sealed class SubscriptionTests(KestrelGateway gateway) : IClassFixture<KestrelGateway>
{
    private const string ProviderA = "demo.uav-a";
    private static readonly StreamKey LevelA = new(ProviderA, "unit-a", "a.level");
    private static readonly StreamKey LevelA2 = new(ProviderA, "unit-a2", "a.level");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_256_character_subscription_id_is_preserved_through_live_delivery()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct);
        var id = new string('s', 256);
        await using var subscription = await client.SubscribeSignalsAsync(
            [LevelA], new SignalSubscriptionOptions { SubscriptionId = id, Delivery = DeliveryMode.EveryObservation },
            Ct).WaitAsync(KestrelGateway.HangGuard, Ct);

        Assert.Equal(id, subscription.SubscriptionId);
        Assert.Equal(id, subscription.Ack.SubscriptionId);
        await using var batches = subscription.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        var batch = await NextAsync(batches);
        Assert.Equal(id, batch.SubscriptionId);
        Assert.NotEmpty(batch.Observations);
    }

    [Fact]
    public async Task Snapshot_then_live_batches_and_an_observation_matches_the_rest_current_state()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct).WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
        Assert.Equal(gateway.Probe.GatewaySessionId, client.ConnectedSystemInfo!.GatewaySessionId);

        await using var subscription = await client.SubscribeSignalsAsync(
            [LevelA],
            new SignalSubscriptionOptions { SubscriptionId = "live-1", Delivery = DeliveryMode.EveryObservation },
            Ct).WaitAsync(KestrelGateway.HangGuard, Ct);

        Assert.Equal("live-1", subscription.SubscriptionId);
        Assert.Equal(SubscriptionStatus.Live, subscription.Status);
        Assert.True(subscription.Ack.Accepted);
        Assert.True(subscription.Ack.Generation > 0);
        Assert.Equal(gateway.Probe.GatewaySessionId, subscription.Ack.GatewaySessionId);
        Assert.Equal(new EffectiveDelivery(DeliveryMode.EveryObservation, null, QualityPolicy.AllObservations, true), subscription.Effective);

        // The snapshot is complete when the handle is returned.
        var snapshot = subscription.Snapshot;
        Assert.NotNull(snapshot);
        Assert.Equal(subscription.Ack.Generation, snapshot.Generation);
        var state = Assert.Single(snapshot.States);
        Assert.Equal(LevelA, new StreamKey(state.ProviderId, state.EntityId, state.SignalId));
        if (state.Latest is { } snapshotLatest)
        {
            Assert.True(snapshotLatest.IngestionSequence <= snapshot.BoundarySequence);
            DiscoveryTests.AssertLevel(snapshotLatest.Value);
        }

        await using var batches = subscription.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        var batch = await NextAsync(batches);
        Assert.Equal(1, batch.BatchSequence);
        Assert.Equal(subscription.Ack.Generation, batch.Generation);
        Assert.All(batch.Observations, o => Assert.True(o.IngestionSequence > snapshot.BoundarySequence));

        // Anchor on what REST reports now: admitted after the boundary, so EveryObservation must deliver it.
        var current = Assert.Single((await client.QueryCurrentSignalsAsync([LevelA], Ct)).Items);
        var expected = current.Latest;
        Assert.NotNull(expected);
        Assert.True(expected.IngestionSequence > snapshot.BoundarySequence);

        // One deadline for the whole search.
        var deadline = DateTime.UtcNow + KestrelGateway.HangGuard;
        var nextSequence = 2L;
        var delivered = Find(batch, expected.ObservationRef);
        while (delivered is null)
        {
            batch = await NextAsync(batches, deadline, () => $"observation {expected.ObservationRef} (ingestion sequence {expected.IngestionSequence}) of {LevelA}");
            Assert.Equal(nextSequence++, batch.BatchSequence);
            delivered = Find(batch, expected.ObservationRef);
        }

        Assert.Equal(ProviderA, delivered.ProviderId);
        Assert.Equal("unit-a", delivered.EntityId);
        Assert.Equal("a.level", delivered.SignalId);
        Assert.NotNull(delivered.SourceTimestamp);
        Assert.Equal(expected.SourceTimestamp, delivered.SourceTimestamp);
        Assert.Equal(expected.ReceivedTimestamp, delivered.ReceivedTimestamp);
        Assert.Equal(expected.IngestionSequence, delivered.IngestionSequence);
        Assert.True(JsonElement.DeepEquals(expected.Value!.Value, delivered.Value!.Value), $"{expected.Value} != {delivered.Value}");
        DiscoveryTests.AssertLevel(delivered.Value);
        Assert.Equal(0, subscription.DroppedBatches);
    }

    [Fact]
    public async Task Every_delivered_level_is_an_integer_in_range_and_every_phase_is_an_enum_symbol()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        StreamKey phaseA = new(ProviderA, "unit-a", "a.phase");
        StreamKey phaseA2 = new(ProviderA, "unit-a2", "a.phase");

        await using var subscription = await client.SubscribeSignalsAsync(
            [LevelA, LevelA2, phaseA, phaseA2],
            new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation, IncludeSnapshot = false },
            Ct);

        Assert.Null(subscription.Snapshot);
        StreamKey[] expected = [LevelA, LevelA2, phaseA, phaseA2];
        var seen = new HashSet<StreamKey>();
        var deadline = DateTime.UtcNow + KestrelGateway.HangGuard;
        await using var batches = subscription.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        while (seen.Count < expected.Length)
        {
            var batch = await NextAsync(batches, deadline, () => "observations of " + string.Join(", ", expected.Except(seen)));
            foreach (var observation in batch.Observations)
            {
                var key = new StreamKey(observation.ProviderId, observation.EntityId, observation.SignalId);
                seen.Add(key);
                if (observation.SignalId == "a.level")
                {
                    DiscoveryTests.AssertLevel(observation.Value);
                }
                else
                {
                    Assert.Equal("a.phase", observation.SignalId);
                    DiscoveryTests.AssertPhase(observation.Value);
                }
            }
        }
    }

    [Fact]
    public async Task A_subscription_id_is_generated_when_none_is_given()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);

        await using var generated = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { IncludeSnapshot = false }, Ct);
        await using var fromRequest = await client.SubscribeSignalsAsync(new SubscribeSignalsRequest(string.Empty, [LevelA2]), Ct);

        Assert.Matches("^sub-[0-9a-f]{32}$", generated.SubscriptionId);
        Assert.Matches("^sub-[0-9a-f]{32}$", fromRequest.SubscriptionId);
        Assert.NotEqual(generated.SubscriptionId, fromRequest.SubscriptionId);
        Assert.Equal(generated.SubscriptionId, generated.Ack.SubscriptionId);
        Assert.NotNull(fromRequest.Snapshot);
    }

    [Fact]
    public async Task Unknown_and_ambiguous_streams_are_rejected_with_every_reason_and_nothing_is_kept()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        StreamKey unknown = new(ProviderA, "unit-a", "a.missing");
        StreamKey ambiguous = new(ProviderA, null, "a.level");

        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() =>
            client.SubscribeSignalsAsync([LevelA, unknown, ambiguous], new SignalSubscriptionOptions { SubscriptionId = "mixed" }, Ct));

        Assert.Equal("mixed", error.SubscriptionId);
        Assert.Equal(ErrorCodes.ValidationFailed, error.Code);
        Assert.Equal([(unknown, ErrorCodes.UnknownStream), (ambiguous, ErrorCodes.AmbiguousTarget)], error.Rejections.Select(r => (r.Stream, r.Code)));
        Assert.Equal(0, client.ActiveSubscriptionCount);

        var onlyUnknown = await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeSignalsAsync([unknown], null, Ct));
        Assert.Equal(ErrorCodes.UnknownStream, onlyUnknown.Code);

        // The rejected ID is free again.
        await using var retry = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "mixed", IncludeSnapshot = false }, Ct);
        Assert.Equal(SubscriptionStatus.Live, retry.Status);
    }

    [Fact]
    public async Task A_duplicate_subscription_id_is_rejected_and_the_first_subscription_keeps_running()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        await using var first = await client.SubscribeSignalsAsync(
            [LevelA],
            new SignalSubscriptionOptions { SubscriptionId = "dup", Delivery = DeliveryMode.EveryObservation, IncludeSnapshot = false },
            Ct);

        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() =>
            client.SubscribeSignalsAsync([LevelA2], new SignalSubscriptionOptions { SubscriptionId = "dup" }, Ct));

        Assert.Equal(ErrorCodes.DuplicateSubscription, error.Code);
        Assert.Equal("dup", error.SubscriptionId);
        Assert.Equal(SubscriptionStatus.Live, first.Status);
        await using var batches = first.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.All((await NextAsync(batches)).Observations, o => Assert.Equal("unit-a", o.EntityId));
    }

    [Fact]
    public async Task Request_level_hub_errors_carry_their_code()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);

        var empty = await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeSignalsAsync([], null, Ct));
        Assert.Equal(ErrorCodes.ValidationFailed, empty.Code);
        Assert.NotNull(empty.InnerException);

        // 501 distinct streams with short keys, so the request stays below the hub's default 32 KiB message limit.
        var tooMany = Enumerable.Range(0, 501).Select(i => new StreamKey(ProviderA, null, $"a.s{i}")).ToList();
        var limit = await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeSignalsAsync(tooMany, null, Ct));
        Assert.Equal(ErrorCodes.LimitExceeded, limit.Code);
        // A hub exception cannot confirm whether registration occurred. Wait for background release.
        await Eventually.TrueAsync(() => client.ActiveSubscriptionCount == 0 && gateway.Probe.SubscriptionCount == 0,
            "release after request-level hub errors");
    }

    [Fact]
    public async Task Cancelling_while_waiting_for_a_batch_is_honoured_and_the_subscription_stays_live()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);

        // Latest with the maximum interval: no batch for a minute.
        await using var subscription = await client.SubscribeSignalsAsync(
            [LevelA],
            new SignalSubscriptionOptions { Delivery = DeliveryMode.Latest, IntervalMs = 60_000, IncludeSnapshot = false },
            Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in subscription.ReadAllAsync(cancel.Token))
            {
                Assert.Fail("No batch was expected.");
            }
        }).WaitAsync(KestrelGateway.HangGuard, Ct);

        Assert.Equal(SubscriptionStatus.Live, subscription.Status);
    }

    [Fact]
    public async Task Concurrent_bff_style_use_of_one_client_is_safe()
    {
        await using var client = gateway.CreateSdkClient();
        var connects = Enumerable.Range(0, 4).Select(_ => client.ConnectAsync(Ct));
        await Task.WhenAll(connects).WaitAsync(KestrelGateway.HangGuard, Ct);

        var work = Enumerable.Range(0, 16).Select(async i =>
        {
            if (i % 2 == 0)
            {
                Assert.Equal(4, (await client.GetCatalogAsync(cancellationToken: Ct)).Signals.Count);
                return;
            }

            await using var subscription = await client.SubscribeSignalsAsync(
                [i % 4 == 1 ? LevelA : LevelA2],
                new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation },
                Ct);
            await using var batches = subscription.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
            Assert.Equal(1, (await NextAsync(batches)).BatchSequence);
        });
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(0, client.ActiveSubscriptionCount);
    }

    private static SignalObservation? Find(SignalBatch batch, string observationRef) =>
        batch.Observations.FirstOrDefault(o => o.ObservationRef == observationRef);

    private static Task<SignalBatch> NextAsync(IAsyncEnumerator<SignalBatch> batches) =>
        NextAsync(batches, DateTime.UtcNow + KestrelGateway.HangGuard, () => "the next batch");

    /// <summary>Next batch before <paramref name="deadline"/>, shared by a whole search; the failure names what is missing.</summary>
    private static async Task<SignalBatch> NextAsync(IAsyncEnumerator<SignalBatch> batches, DateTime deadline, Func<string> missing)
    {
        var remaining = deadline - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            Assert.Fail($"Not received within {KestrelGateway.HangGuard}: {missing()}.");
        }

        bool more;
        try
        {
            more = await batches.MoveNextAsync().AsTask().WaitAsync(remaining, Ct);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"Not received within {KestrelGateway.HangGuard}: {missing()}.");
            throw;
        }

        Assert.True(more, $"The subscription ended before {missing()} arrived.");
        return batches.Current;
    }
}
