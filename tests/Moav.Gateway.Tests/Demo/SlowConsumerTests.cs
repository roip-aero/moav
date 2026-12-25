using Microsoft.AspNetCore.SignalR.Client;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;

namespace Moav.Gateway.Tests.Demo;

/// <summary>
/// SUB-01, verification.md workflow 7: two consumers of the same streams during a burst, one of them stalled on its first
/// delivery. Only the stalled one loses observations, and it is told.
/// </summary>
public sealed class SlowConsumerTests
{
    private const string B = DemoGateway.B;

    /// <summary>Signals of one report of source B.</summary>
    private const int Signals = 5;

    /// <summary>Reports one stepped event of the burst scenario produces.</summary>
    private const int Copies = 5;

    private const int Bursts = 3;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_stalled_consumer_gets_a_delivery_gap_and_the_other_consumer_gets_everything()
    {
        await using var gateway = await DemoGateway.StartAsync(manualClock: true, ("Ingestion:SubscriptionQueueCapacity", "40"));
        await gateway.ControlAsync(B, "pause");
        gateway.Clock!.Advance(TimeSpan.FromMinutes(1));

        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.Dispatcher.SendHookForTests = (name, subscription) =>
            name == HubNames.SignalBatch && subscription == "stalled" && stalled.TrySetResult() ? release.Task : Task.CompletedTask;

        var catalog = await gateway.GetAsync<System.Text.Json.Nodes.JsonObject>("catalog");
        StreamKey[] streams = [.. catalog["signals"]!.AsArray()
            .Where(s => (string)s!["providerId"]! == B)
            .Select(s => new StreamKey(B, "unit-b", (string)s!["id"]!))];
        Assert.Equal(Signals, streams.Length);

        await using var slowConnection = gateway.CreateHubConnection();
        await using var fastConnection = gateway.CreateHubConnection();
        var slow = new HubRecorder(slowConnection);
        var fast = new HubRecorder(fastConnection);
        await slowConnection.StartAsync(Token);
        await fastConnection.StartAsync(Token);
        try
        {
            foreach (var (connection, id) in new[] { (slowConnection, "stalled"), (fastConnection, "live") })
            {
                var ack = await connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals,
                    new SubscribeSignalsRequest(id, streams, DeliveryMode.EveryObservation, IncludeSnapshot: false), Token);
                Assert.True(ack.Accepted);
            }

            await slow.NextAsync<SubscriptionAck>("stalled");
            await fast.NextAsync<SubscriptionAck>("live");

            var received = new List<SignalBatch>();
            await gateway.ControlAsync(B, "step", new { count = 1 });
            await ReceiveAsync(gateway, fast, received, Signals);
            await DemoGateway.UntilAsync(() => Task.FromResult(stalled.Task.IsCompleted), "the stalled delivery");

            // The live consumer drains each burst before the next, while the stalled one's queue fills and overflows.
            await gateway.ControlAsync(B, "scenario", new { scenario = "burst" });
            for (var burst = 1; burst <= Bursts; burst++)
            {
                await gateway.ControlAsync(B, "step", new { count = 1 });
                await ReceiveAsync(gateway, fast, received, Signals + (burst * Copies * Signals));
            }

            release.SetResult();
            await slow.NextAsync<SignalBatch>("stalled");
            var gap = await slow.NextAsync<DeliveryGap>("stalled");
            Assert.Equal(Bursts * Copies * Signals, gap.Lost);
            Assert.Equal(1, gap.AfterBatchSequence);
            Assert.Equal("queueOverflow", gap.Reason);
            Assert.True(gap.Closed);

            // No gap and no hole for the other consumer, which goes on receiving after the stalled one is closed.
            await gateway.ControlAsync(B, "scenario", new { scenario = "normal" });
            await gateway.ControlAsync(B, "step", new { count = 1 });
            var total = Signals + (Bursts * Copies * Signals) + Signals;
            await ReceiveAsync(gateway, fast, received, total);
            Assert.Equal(Enumerable.Range(1, received.Count).Select(i => (long)i), received.Select(b => b.BatchSequence));
            var sequences = received.SelectMany(b => b.Observations).Select(o => (o.IngestionSequence, o.SignalId)).ToList();
            Assert.Equal(total, sequences.Distinct().Count());
            Assert.False(fast.HasPending("live"));
            Assert.False(slow.HasPending("stalled"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    /// <summary>Advances past the batch delay until the consumer holds <paramref name="total"/> observations.</summary>
    private static async Task ReceiveAsync(DemoGateway gateway, HubRecorder recorder, List<SignalBatch> received, int total)
    {
        await DemoGateway.UntilAsync(
            async () =>
            {
                gateway.Clock!.Advance(TimeSpan.FromMilliseconds(50));
                while (recorder.HasPending("live"))
                {
                    // Anything other than a batch, a delivery gap included, fails here.
                    received.Add(await recorder.NextAsync<SignalBatch>("live"));
                }

                return received.Sum(b => b.Observations.Count) >= total;
            },
            $"{total} observations");
        Assert.Equal(total, received.Sum(b => b.Observations.Count));
    }
}
