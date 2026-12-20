using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

/// <summary>Connection sharing, release and leak checks, each on its own gateway so registry counts are exact.</summary>
public sealed class LifecycleTests : IAsyncLifetime
{
    private const string ProviderA = "demo.uav-a";
    private static readonly StreamKey LevelA = new(ProviderA, "unit-a", "a.level");
    private static readonly StreamKey ReadingA2 = new(ProviderA, "unit-a2", "a.reading-x");

    private readonly KestrelGateway gateway = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private GatewayProbe Probe => gateway.Probe;

    public ValueTask InitializeAsync() => gateway.InitializeAsync();

    public async ValueTask DisposeAsync() => await gateway.DisposeAsync();

    [Fact]
    public async Task Concurrent_connect_calls_share_one_connection_and_connect_is_idempotent()
    {
        await using var client = gateway.CreateSdkClient();

        var attempts = Enumerable.Range(0, 8).Select(_ => Task.Run(() => client.ConnectAsync(Ct), Ct)).ToList();
        await Task.WhenAll(attempts).WaitAsync(KestrelGateway.HangGuard, Ct);
        await client.ConnectAsync(Ct);

        Assert.Equal(ConnectionStatus.Connected, client.Status);
        await Eventually.TrueAsync(() => Probe.ConnectionCount == 1, "one hub connection");
        await using var subscription = await client.SubscribeSignalsAsync([LevelA], null, Ct);
        Assert.Equal(1, Probe.ConnectionCount);
    }

    [Fact]
    public async Task Disposing_or_unsubscribing_handles_releases_every_gateway_registration()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var one = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation }, Ct);
        var two = await client.SubscribeSignalsAsync([ReadingA2, LevelA], null, Ct);

        Assert.Equal(2, Probe.SubscriptionCount);
        Assert.Equal(2, Probe.InterestedStreamCount);
        await Eventually.TrueAsync(() => Probe.ActiveDeliveryLoops == 2, "two delivery loops");

        await one.DisposeAsync();
        await one.DisposeAsync();
        Assert.Equal(SubscriptionStatus.Closed, one.Status);
        Assert.Equal(1, Probe.SubscriptionCount);
        await Eventually.TrueAsync(() => Probe.ActiveDeliveryLoops == 1, "the released loop to end");

        await client.UnsubscribeAsync(two, Ct);
        await client.UnsubscribeAsync(two, Ct);
        Assert.Equal(SubscriptionStatus.Closed, two.Status);
        await two.Completion.WaitAsync(KestrelGateway.HangGuard, Ct);
        await Eventually.TrueAsync(
            () => Probe.SubscriptionCount == 0 && Probe.InterestedStreamCount == 0 && Probe.ActiveDeliveryLoops == 0,
            $"every subscription to be released ({Probe})");
        Assert.Equal(1, Probe.ConnectionCount);
        Assert.Equal(0, client.ActiveSubscriptionCount);

        await client.DisposeAsync();
        await Eventually.TrueAsync(() => Probe.IsEmpty, $"the gateway to be empty ({Probe})");
    }

    [Fact]
    public async Task Disposing_the_client_closes_handles_and_leaves_nothing_on_the_gateway()
    {
        var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var subscription = await client.SubscribeSignalsAsync([LevelA, ReadingA2], new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation }, Ct);
        await using var batches = subscription.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await batches.MoveNextAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct));

        await client.DisposeAsync();
        await client.DisposeAsync();

        Assert.Equal(SubscriptionStatus.Closed, subscription.Status);
        await subscription.Completion.WaitAsync(KestrelGateway.HangGuard, Ct);
        await subscription.DisposeAsync();

        // Buffered batches drain, then enumeration ends.
        while (await batches.MoveNextAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct))
        {
        }

        await Eventually.TrueAsync(() => Probe.IsEmpty, $"the gateway to be empty ({Probe})");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.UnsubscribeAsync(subscription, Ct));
    }

    [Fact]
    public async Task Disconnect_closes_subscriptions_and_the_client_can_connect_again()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var first = await client.SubscribeSignalsAsync([LevelA], null, Ct);
        var firstGeneration = first.Ack.Generation;

        await client.DisconnectAsync(Ct);

        Assert.Equal(ConnectionStatus.Disconnected, client.Status);
        Assert.Equal(SubscriptionStatus.Closed, first.Status);
        await Eventually.TrueAsync(() => Probe.IsEmpty, $"the gateway to be empty ({Probe})");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SubscribeSignalsAsync([LevelA], null, Ct));

        // REST is independent of the real-time connection.
        Assert.Equal(4, (await client.GetCatalogAsync(cancellationToken: Ct)).Signals.Count);

        await client.ConnectAsync(Ct);
        await using var second = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = first.SubscriptionId }, Ct);
        Assert.True(second.Ack.Generation > firstGeneration);
        Assert.Equal(1, Probe.ConnectionCount);
        Assert.Equal(1, Probe.SubscriptionCount);
    }

    [Fact]
    public async Task A_full_buffer_under_the_fault_policy_faults_the_handle_and_releases_it_on_the_gateway()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);

        var subscription = await client.SubscribeSignalsAsync(
            [LevelA],
            new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation, IncludeSnapshot = false, BufferCapacity = 1, OverflowPolicy = SubscriptionOverflowPolicy.Fault },
            Ct);

        // Never read: the second batch overflows the one-batch buffer.
        var failure = await Assert.ThrowsAsync<MoavSubscriptionException>(() => subscription.Completion.WaitAsync(KestrelGateway.HangGuard, Ct));

        Assert.Equal(MoavSubscriptionException.BufferOverflowCode, failure.Code);
        Assert.Equal(SubscriptionStatus.Faulted, subscription.Status);
        Assert.Same(failure, subscription.Failure);
        var read = new List<SignalBatch>();
        var thrown = await Assert.ThrowsAsync<MoavSubscriptionException>(async () =>
        {
            await foreach (var batch in subscription.ReadAllAsync(Ct))
            {
                read.Add(batch);
            }
        });
        Assert.Same(failure, thrown);
        Assert.Equal(1, Assert.Single(read).BatchSequence);
        await Eventually.TrueAsync(() => Probe.SubscriptionCount == 0 && Probe.ActiveDeliveryLoops == 0, $"the faulted subscription to be released ({Probe})");
        Assert.Equal(ConnectionStatus.Connected, client.Status);
    }

    [Fact]
    public async Task A_full_buffer_under_drop_oldest_keeps_the_newest_batches_and_counts_the_loss()
    {
        await using var client = gateway.CreateSdkClient(options => options.SubscriptionBufferCapacity = 2);
        await client.ConnectAsync(Ct);

        await using var subscription = await client.SubscribeSignalsAsync(
            [LevelA],
            new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation, IncludeSnapshot = false },
            Ct);
        Assert.Equal(2, subscription.BufferCapacity);
        Assert.Equal(SubscriptionOverflowPolicy.DropOldest, subscription.OverflowPolicy);

        await Eventually.TrueAsync(() => subscription.DroppedBatches > 0, "a dropped batch");

        Assert.Equal(SubscriptionStatus.Live, subscription.Status);
        await using var batches = subscription.ReadAllAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await batches.MoveNextAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct));
        Assert.True(batches.Current.BatchSequence > 1, "The oldest batch should have been dropped.");
    }

    [Fact]
    public async Task A_closing_delivery_gap_faults_the_handle_with_a_distinct_code()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var subscription = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { IncludeSnapshot = false }, Ct);
        var routed = (Internal.SignalSubscription)subscription;

        // The gateway does not emit DeliveryGap yet (pending fix round); dispatch the event exactly as the hub handler does.
        var gap = new DeliveryGap(subscription.Ack.GatewaySessionId, subscription.Ack.Generation, subscription.SubscriptionId, subscription.Ack.Revision, 3, 42, "queueOverflow", Closed: true);
        client.OnDeliveryGap(routed.Connection, gap);

        Assert.Equal(SubscriptionStatus.Faulted, subscription.Status);
        Assert.Equal(42, subscription.LostObservations);
        Assert.Same(gap, subscription.LastDeliveryGap);
        var failure = await Assert.ThrowsAsync<MoavSubscriptionException>(() => subscription.Completion);
        Assert.Equal(MoavSubscriptionException.DeliveryGapCode, failure.Code);
        Assert.Same(gap, failure.Gap);
        await Assert.ThrowsAsync<MoavSubscriptionException>(async () =>
        {
            await foreach (var _ in subscription.ReadAllAsync(Ct))
            {
            }
        });
        Assert.Equal(0, client.ActiveSubscriptionCount);
    }

    [Fact]
    public async Task Losing_the_gateway_interrupts_subscriptions_and_disposal_stops_reconnecting()
    {
        var client = gateway.CreateSdkClient(options => options.ConnectTimeout = TimeSpan.FromSeconds(5));
        try
        {
            await client.ConnectAsync(Ct);
            var subscription = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { Delivery = DeliveryMode.EveryObservation }, Ct);

            await gateway.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), Ct);

            var failure = await Assert.ThrowsAsync<MoavConnectionException>(() => subscription.Completion.WaitAsync(KestrelGateway.HangGuard, Ct));
            Assert.Equal(SubscriptionStatus.Interrupted, subscription.Status);
            Assert.Same(failure, subscription.Failure);
            await Assert.ThrowsAsync<MoavConnectionException>(async () =>
            {
                await foreach (var _ in subscription.ReadAllAsync(Ct))
                {
                }
            });
            Assert.True(client.Status is ConnectionStatus.Reconnecting or ConnectionStatus.Disconnected, $"Status {client.Status}.");
            await Assert.ThrowsAnyAsync<Exception>(() => client.SubscribeSignalsAsync([LevelA], null, Ct));
        }
        finally
        {
            await client.DisposeAsync().AsTask().WaitAsync(KestrelGateway.HangGuard, Ct);
        }

        Assert.Equal(ConnectionStatus.Disposed, client.Status);
    }
}
