using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Client.Tests;

public sealed class HubFaultTests : IAsyncLifetime
{
    private const string ProviderA = "demo.uav-a";
    private static readonly StreamKey LevelA = new(ProviderA, "unit-a", "a.level");

    private readonly HubSeams faults = new();
    private readonly KestrelGateway gateway;

    public HubFaultTests() => gateway = new KestrelGateway(faults);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private GatewayProbe Probe => gateway.Probe;

    public ValueTask InitializeAsync() => gateway.InitializeAsync();

    public async ValueTask DisposeAsync() => await gateway.DisposeAsync();

    [Fact]
    public async Task A_failed_unsubscribe_is_retried_until_the_gateway_releases_the_subscription()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var subscription = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "sticky" }, Ct);
        faults.FailNextUnsubscribe(1);

        var unsubscribe = client.UnsubscribeAsync(subscription, Ct);

        // The first invocation failed: the release is not proven, so the ID stays reserved and the gateway still holds it.
        await Eventually.TrueAsync(() => faults.UnsubscribeInvocations >= 1, "the first unsubscribe");
        if (faults.UnsubscribeInvocations == 1)
        {
            Assert.False(unsubscribe.IsCompleted);
            Assert.Equal(1, client.ActiveSubscriptionCount);
        }

        await unsubscribe.WaitAsync(KestrelGateway.HangGuard, Ct);

        Assert.Equal(2, faults.UnsubscribeInvocations);
        Assert.Equal(SubscriptionStatus.Closed, subscription.Status);
        await Eventually.TrueAsync(
            () => Probe.SubscriptionCount == 0 && Probe.InterestedStreamCount == 0 && Probe.ActiveDeliveryLoops == 0,
            $"the gateway registry to be empty ({Probe})");
        Assert.Equal(0, client.ActiveSubscriptionCount);
        Assert.Equal(1, Probe.ConnectionCount);
        Assert.Equal(ConnectionStatus.Connected, client.Status);
    }

    [Fact]
    public async Task A_result_that_contradicts_the_acknowledgement_event_is_a_protocol_error_and_is_released()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        faults.RewriteSubscribeResult = ack => ack with { Revision = ack.Revision + 1 };

        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "odd" }, Ct));

        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
        Assert.Contains("revision", error.Message, StringComparison.Ordinal);
        await Eventually.TrueAsync(
            () => Probe.SubscriptionCount == 0 && Probe.ActiveDeliveryLoops == 0 && client.ActiveSubscriptionCount == 0,
            $"the subscription to be released ({Probe})");
        Assert.Equal(1, Probe.ConnectionCount);

        faults.RewriteSubscribeResult = null;
        await using var renewed = await client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { SubscriptionId = "odd" }, Ct);
        Assert.Equal(SubscriptionStatus.Live, renewed.Status);
    }

    [Fact]
    public async Task A_reservation_that_waits_through_a_reconnect_subscribes_on_the_current_connection()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        var options = new SignalSubscriptionOptions { SubscriptionId = "same" };
        var first = await client.SubscribeSignalsAsync([LevelA], options, Ct);

        // Its release keeps failing, so the ID stays reserved and the next subscribe with that ID waits.
        faults.FailNextUnsubscribe(1000);
        var disposing = first.DisposeAsync().AsTask();
        await Eventually.TrueAsync(() => faults.UnsubscribeInvocations >= 1, "the first, failing, unsubscribe");
        var second = client.SubscribeSignalsAsync([LevelA], options, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        Assert.False(second.IsCompleted);

        // The reconnect ends the first registration with the old connection, which frees the ID.
        gateway.AbortHubConnections();
        await using var renewed = await second.WaitAsync(KestrelGateway.HangGuard, Ct);
        faults.FailNextUnsubscribe(0);
        await disposing.WaitAsync(KestrelGateway.HangGuard, Ct);
        Assert.Equal(SubscriptionStatus.Live, renewed.Status);
        await Eventually.TrueAsync(() => Probe.SubscriptionCount == 1, $"one registration ({Probe})");

        // Bound to the current connection epoch, so disposal really unsubscribes.
        await renewed.DisposeAsync();
        await Eventually.TrueAsync(() => Probe.SubscriptionCount == 0 && Probe.ActiveDeliveryLoops == 0, $"no registration ({Probe})");
        Assert.Equal(1, Probe.ConnectionCount);
        Assert.Equal(0, client.ActiveSubscriptionCount);
    }

    [Fact]
    public async Task A_result_with_different_effective_delivery_is_a_protocol_error_and_is_released()
    {
        await using var client = gateway.CreateSdkClient();
        await client.ConnectAsync(Ct);
        faults.RewriteSubscribeResult = ack => ack with { Effective = ack.Effective! with { Delivery = DeliveryMode.EveryObservation, IntervalMs = 999 } };

        var error = await Assert.ThrowsAsync<MoavSubscriptionException>(() => client.SubscribeSignalsAsync([LevelA], new SignalSubscriptionOptions { Delivery = DeliveryMode.Latest }, Ct));

        Assert.Equal(MoavSubscriptionException.ProtocolErrorCode, error.Code);
        Assert.Contains("effective", error.Message, StringComparison.Ordinal);
        await Eventually.TrueAsync(
            () => Probe.SubscriptionCount == 0 && Probe.ActiveDeliveryLoops == 0 && client.ActiveSubscriptionCount == 0,
            $"the subscription to be released ({Probe})");
        Assert.Equal(1, Probe.ConnectionCount);
    }
}
