using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moav.Client;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Examples.Bff.Downstream;
using Moav.Examples.Bff.Hosting;
using Moav.Examples.Bff.Tests.Fakes;

namespace Moav.Examples.Bff.Tests.Hosting;

public sealed class RecoveryTests
{
    [Fact]
    public async Task Recovery_updates_freshness_at_the_same_sequence()
    {
        var token = TestContext.Current.CancellationToken;
        var client = FakeClient.Create();
        var signal = FakeHistory.Create().Occurrence(1).Signals.Single();
        CurrentSignalsResult Current(Freshness freshness) => new("session", "r1",
            [new("src", "one", "sig", signal, signal, freshness, FakeHistory.Start.AddMinutes(1))]);
        client.Current = Current(Freshness.Fresh);
        var link = new GatewayLink("primary", client.Client, TimeProvider.System);
        await using var manager = link.Subscriptions;
        var session = new LiveSession(link, [new("src", "one", "sig")], TimeSpan.Zero);
        var acquiring = session.AcquireAsync(token);
        var upstream = (await client.NextCallAsync()).Signals(snapshot: false);
        await using var events = session.RunAsync(await acquiring, token).GetAsyncEnumerator(token);
        async Task<object> Next()
        {
            Assert.True(await events.MoveNextAsync().AsTask().WaitAsync(Wait.Limit, token));
            return events.Current.Data;
        }

        Assert.Equal(new UpstreamDto(UpstreamState.Live), await Next());
        Assert.Equal(ReadingQuality.Good, Assert.Single(Assert.IsType<ReadingsDto>(await Next()).Readings).Quality);
        upstream.SetStatus(SubscriptionStatus.Interrupted);
        Assert.Equal(new UpstreamDto(UpstreamState.Stale), await Next());
        client.Current = Current(Freshness.Stale);
        upstream.Restore(snapshot: false);
        Assert.Equal(new UpstreamDto(UpstreamState.Live), await Next());
        upstream.SetStatus(SubscriptionStatus.Interrupted);
        Assert.Equal(ReadingQuality.Stale, Assert.Single(Assert.IsType<ReadingsDto>(await Next()).Readings).Quality);
    }

    [Fact]
    public async Task Incompatible_gateway_gets_only_one_connection_attempt_across_retries()
    {
        var token = TestContext.Current.CancellationToken;
        var client = FakeClient.Create();
        var attempts = 0;
        var checks = 0;
        client.Connect = () => attempts++;
        client.Status = () =>
        {
            Interlocked.Increment(ref checks);
            return attempts == 0 ? ConnectionStatus.Disconnected : ConnectionStatus.Incompatible;
        };
        var link = new GatewayLink("primary", client.Client, TimeProvider.System);
        using var connector = new GatewayConnector([link], Options.Create(new BffOptions { RetryDelayMs = 10 }),
            TimeProvider.System, NullLogger<GatewayConnector>.Instance);
        await connector.StartAsync(token);
        await Wait.UntilAsync(() => Volatile.Read(ref checks) >= 6);
        await connector.StopAsync(token);
        Assert.Equal(1, attempts);
    }
}
