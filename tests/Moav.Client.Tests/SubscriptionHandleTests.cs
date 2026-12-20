using Microsoft.AspNetCore.SignalR.Client;
using Moav.Client.Internal;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

/// <summary>
/// Event ordering on one handle, independent of the gateway's current ordering: the target contract sends SubscriptionAck,
/// then Snapshot*, SnapshotComplete and SignalBatch; earlier gateways send the snapshot before the invocation result and may
/// send the first batch before it too. Either way nothing is lost or applied twice.
/// </summary>
public sealed class SubscriptionHandleTests : IAsyncLifetime
{
    private const string Session = "gw-000000000001";
    private static readonly StreamKey Level = new("demo.uav-a", "unit-a", "a.level");

    private readonly CommunicationClient client = new(new CommunicationClientOptions { BaseAddress = new Uri("http://gateway.test/") });
    private readonly HubConnection connection = new HubConnectionBuilder().WithUrl(new Uri("http://gateway.test/hubs/v1/communication")).Build();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await connection.DisposeAsync();
        await client.DisposeAsync();
    }

    [Fact]
    public async Task Ack_event_snapshot_and_batches_drive_the_handle_and_the_invocation_result_only_confirms()
    {
        var handle = Create(includeSnapshot: true);
        Assert.Equal(SubscriptionStatus.Pending, handle.Status);

        handle.Accept(Ack(generation: 7));
        Assert.Equal(SubscriptionStatus.Initializing, handle.Status);
        handle.OnSnapshot(Chunk(7, State()));
        handle.OnSnapshot(Chunk(7, State()));
        handle.OnSnapshotComplete(new SnapshotComplete(Session, 7, "s", 1, 10));
        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        handle.OnBatch(Batch(7, 1));
        handle.Accept(Ack(generation: 7) with { Revision = 99 });

        Assert.Equal(1, handle.Ack.Revision);
        var snapshot = await handle.SnapshotReady.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Same(snapshot, handle.Snapshot);
        Assert.Equal(2, snapshot!.States.Count);
        Assert.Equal(10, snapshot.BoundarySequence);
        Assert.Equal(1, (await FirstAsync(handle)).BatchSequence);
    }

    [Fact]
    public async Task Events_before_the_acknowledgement_are_buffered_and_other_generations_ignored()
    {
        var handle = Create(includeSnapshot: true);

        handle.OnSnapshot(Chunk(7, State()));
        handle.OnSnapshotComplete(new SnapshotComplete(Session, 7, "s", 1, 10));
        handle.OnBatch(Batch(7, 1));
        handle.Accept(Ack(generation: 7));
        handle.OnBatch(Batch(6, 1));
        handle.OnBatch(Batch(7, 2));

        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        Assert.Single(handle.Snapshot!.States);
        await handle.DisposeAsync();
        Assert.Equal([1L, 2L], await handle.ReadAllAsync(Ct).Select(b => b.BatchSequence).ToListAsync(Ct));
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
    public void A_non_closing_gap_is_counted_and_the_handle_stays_live()
    {
        var handle = Create(includeSnapshot: false);
        handle.Accept(Ack(generation: 3));

        Assert.False(handle.OnGap(new DeliveryGap(Session, 3, "s", 1, 4, 5, "queueOverflow", Closed: false)));
        Assert.False(handle.OnGap(new DeliveryGap(Session, 2, "s", 1, 4, 100, "queueOverflow", Closed: true)));

        Assert.Equal(SubscriptionStatus.Live, handle.Status);
        Assert.Equal(5, handle.LostObservations);
        Assert.Equal(4, handle.LastDeliveryGap!.AfterBatchSequence);
    }

    private SignalSubscription Create(bool includeSnapshot) =>
        new(client, connection, new SubscribeSignalsRequest("s", [Level], DeliveryMode.EveryObservation, IncludeSnapshot: includeSnapshot), 16, SubscriptionOverflowPolicy.DropOldest);

    private static SubscriptionAck Ack(long generation) =>
        new(Session, generation, "s", 1, true, new EffectiveDelivery(DeliveryMode.EveryObservation, null, QualityPolicy.AllObservations, true), []);

    private static SnapshotChunk Chunk(long generation, CurrentSignalState state) => new(Session, generation, "s", 1, 10, [state]);

    private static CurrentSignalState State() =>
        new(Level.ProviderId, Level.EntityId, Level.Id, null, null, Freshness.NeverReceived, DateTimeOffset.UnixEpoch);

    private static SignalBatch Batch(long generation, long sequence) => new(Session, generation, "s", 1, sequence, []);

    private static async Task<SignalBatch> FirstAsync(ISignalSubscription handle)
    {
        await using var batches = handle.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await batches.MoveNextAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct));
        return batches.Current;
    }
}
