using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

public sealed class DeliveryGapTests
{
    [Fact]
    public async Task A_closing_delivery_gap_faults_the_handle_with_a_distinct_code()
    {
        var ct = TestContext.Current.CancellationToken;
        // Each report produces four observations together. A queue of two must overflow.
        await using var gateway = new KestrelGateway { SubscriptionQueueCapacity = 2 };
        await gateway.InitializeAsync();
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(ct);
        var catalog = await client.GetCatalogAsync(cancellationToken: ct);
        var streams = catalog.Signals.Select(signal => new StreamKey(signal.ProviderId, "unit-a", signal.Id)).ToArray();
        var options = new SignalSubscriptionOptions { IncludeSnapshot = false, Delivery = DeliveryMode.EveryObservation };
        await using var subscription = await client.SubscribeSignalsAsync(streams, options, ct);

        var failure = await Assert.ThrowsAsync<MoavSubscriptionException>(() => subscription.Completion.WaitAsync(KestrelGateway.HangGuard, ct));
        Assert.Equal(MoavSubscriptionException.DeliveryGapCode, failure.Code);
        var gap = Assert.IsType<DeliveryGap>(failure.Gap);
        Assert.True(gap.Closed);
        Assert.Equal("queueOverflow", gap.Reason);
        Assert.Equal(0, gap.AfterBatchSequence);
        Assert.True(gap.Lost >= 4);
        Assert.Equal(SubscriptionStatus.Faulted, subscription.Status);
        Assert.Equal(gap.Lost, subscription.LostObservations);
        Assert.Same(gap, subscription.LastDeliveryGap);
        await Assert.ThrowsAsync<MoavSubscriptionException>(async () =>
        {
            await foreach (var _ in subscription.ReadAllAsync(ct))
            {
            }
        });

        await Eventually.TrueAsync(
            () => client.ActiveSubscriptionCount == 0 && gateway.Probe.SubscriptionCount == 0 && gateway.Probe.ActiveDeliveryLoops == 0,
            "the closed subscription to be released on both sides");
    }
}
