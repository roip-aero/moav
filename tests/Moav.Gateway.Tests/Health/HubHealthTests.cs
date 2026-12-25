using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Moav.Contracts.Subscriptions;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests.Health;

public sealed class HubHealthTests
{
    [Fact]
    public async Task SlowClientCoalescesWithoutHoldingUpProviderOrOtherClient()
    {
        var provider = new ScriptedProvider(Fixtures.Catalog());
        await using var host = new ScriptedGatewayFactory(provider);
        await host.WaitUntilReadyAsync();
        var token = TestContext.Current.CancellationToken;
        await using var slow = host.CreateHubConnection();
        await using var fast = host.CreateHubConnection();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowEvents = Listen(slow);
        var fastEvents = Listen(fast);
        await slow.StartAsync(token);
        await fast.StartAsync(token);
        foreach (var (client, id, events) in new[] { (slow, "slow", slowEvents), (fast, "fast", fastEvents) })
        {
            await client.InvokeAsync("SubscribeHealth", new { subscriptionId = id }, token);
            Assert.Equal("ack", await Next(events));
            Assert.Equal("connected", await Next(events));
        }

        host.Dispatcher.SendHookForTests = (name, id) =>
        {
            if (name != "HealthChanged" || id != "slow")
            {
                return Task.CompletedTask;
            }

            blocked.TrySetResult();
            return release.Task;
        };
        provider.Change("demo.uav-a", SourceConnectivity.Faulted);
        await blocked.Task.WaitAsync(ProviderGatewayFactory.HangGuard, token);
        Assert.Equal("faulted", await Next(fastEvents));
        for (var i = 0; i < 100; i++)
        {
            provider.Change("demo.uav-a", SourceConnectivity.Reconnecting);
        }

        provider.Change("demo.uav-a", SourceConnectivity.Connected, SourceActivity.Active);
        release.SetResult();
        Assert.Equal("faulted", await Next(slowEvents));
        Assert.Equal("connected", await Next(slowEvents));
        Assert.True(await slow.InvokeAsync<bool>("Unsubscribe", "slow", token));
        Assert.False(await slow.InvokeAsync<bool>("Unsubscribe", "slow", token));
        await fast.StopAsync(token);
        await Eventually.TrueAsync(() => host.Dispatcher.ActiveDeliveryLoops == 0, "health cleanup");

        async Task<string> Next(ChannelReader<string> events) =>
            await events.ReadAsync(token).AsTask().WaitAsync(ProviderGatewayFactory.HangGuard, token);
    }

    private static ChannelReader<string> Listen(HubConnection connection)
    {
        var events = Channel.CreateUnbounded<string>();
        connection.On<SubscriptionAck>("SubscriptionAck", _ => { events.Writer.TryWrite("ack"); });
        connection.On<HealthChanged>("HealthChanged", change => { events.Writer.TryWrite(change.Health.Sources[0].Connectivity); });
        return events.Reader;
    }
}
