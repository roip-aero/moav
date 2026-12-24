using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.Identity;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests.Delivery;

/// <summary>
/// Latest coalescing through the real hub, ingestion pipeline and delivery loop, on manually controlled time. The
/// timeline is shared with the TypeScript SDK tests.
/// </summary>
public sealed class LatestCoalescingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Latest_delivers_exactly_the_newest_observation_at_each_interval_boundary()
    {
        var timeline = JsonSerializer.Deserialize<Timeline>(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "latest-timeline", "v1.json"), Ct),
            MoavJson.Options)!;
        var sample = Fixtures.Report("valid-unit-a-1");
        var start = sample.SourceTimestamp!.Value.AddSeconds(1);
        var clock = new DeliveryClock(start, TimeSpan.FromMilliseconds(timeline.IntervalMs));
        await using var factory = new ScriptedGatewayFactory(new ScriptedProvider(Fixtures.Catalog())) { Clock = clock };
        await factory.WaitUntilReadyAsync();
        await using var connection = factory.CreateHubConnection();
        var recorder = new HubRecorder(connection);
        await connection.StartAsync(Ct);
        var sends = 0;
        factory.Dispatcher.SendHookForTests = (name, _) =>
        {
            if (name == HubNames.SignalBatch)
            {
                Interlocked.Increment(ref sends);
            }

            return Task.CompletedTask;
        };
        var request = new SubscribeSignalsRequest("latest", [timeline.Stream], DeliveryMode.Latest,
            IntervalMs: timeline.IntervalMs, IncludeSnapshot: false);
        Assert.True((await connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals, request, Ct)).Accepted);
        await recorder.NextAsync<SubscriptionAck>("latest");

        var live = factory.Runtime.Data!.Live;
        var now = 0;
        var emitted = 0;
        var delivered = 0;
        var windowOpen = false;

        void AdvanceTo(int at)
        {
            clock.Advance(TimeSpan.FromMilliseconds(at - now));
            now = at;
        }

        async Task DeliverAsync(Batch expected)
        {
            // Nothing may leave before the boundary; the armed timer below proves the loop cannot wake early.
            Assert.Equal(delivered, Volatile.Read(ref sends));
            AdvanceTo(expected.AtMs);
            var batch = await recorder.NextAsync<SignalBatch>("latest");
            delivered++;
            windowOpen = false;
            Assert.Equal(long.Parse(expected.BatchSequence, CultureInfo.InvariantCulture), batch.BatchSequence);
            Assert.Equal(
                expected.Observations.Select(o => (timeline.Stream, o.IngestionSequence, o.Value, start.AddMilliseconds(o.ReceivedAtMs))),
                batch.Observations.Select(o => (new StreamKey(o.ProviderId, o.EntityId, o.SignalId),
                    o.IngestionSequence.ToString(CultureInfo.InvariantCulture), o.Value!.Value.GetInt32(), o.ReceivedTimestamp)));
        }

        foreach (var emission in timeline.Emissions)
        {
            // A boundary is delivered before an observation admitted at the same instant, which opens the next window.
            if (delivered < timeline.Batches.Count && timeline.Batches[delivered].AtMs <= emission.AtMs)
            {
                await DeliverAsync(timeline.Batches[delivered]);
            }

            AdvanceTo(emission.AtMs);
            var data = JsonNode.Parse(sample.Data.GetRawText())!;
            data["sampleLevel"] = emission.Value;
            factory.Provider.Emit(new IncomingReport(sample.ProviderId, sample.EntityId, sample.ReportId, sample.SchemaVersion,
                JsonSerializer.SerializeToElement(data), start.AddMilliseconds(emission.AtMs), sample.SourceSessionId,
                $"timeline-{emission.AtMs}"));
            emitted++;
            await Eventually.TrueAsync(() => live.CommittedSequence == emitted, $"admission at {emission.AtMs} ms");

            if (!windowOpen)
            {
                // The first pending observation arms one full interval; advancing only after that makes time exact.
                Assert.Equal(TimeSpan.FromMilliseconds(timeline.IntervalMs), await clock.NextDeliveryDelayAsync(Ct));
                windowOpen = true;
            }
        }

        await DeliverAsync(timeline.Batches[delivered]);
        Assert.Equal(timeline.Batches.Count, delivered);
        Assert.Equal(delivered, Volatile.Read(ref sends));
        // Later arrivals in a window neither restarted nor added a delivery wait.
        Assert.False(clock.HasDeliveryDelay);
    }

    /// <summary>
    /// Reports each timer no longer than the delivery interval once it is registered. On this host only the delivery
    /// loop arms such short timers (the send timeout is ten seconds).
    /// </summary>
    private sealed class DeliveryClock(DateTimeOffset start, TimeSpan interval) : FakeTimeProvider(start)
    {
        private readonly Channel<TimeSpan> delays = Channel.CreateUnbounded<TimeSpan>();

        public bool HasDeliveryDelay => delays.Reader.TryPeek(out _);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime > TimeSpan.Zero && dueTime <= interval)
            {
                delays.Writer.TryWrite(dueTime);
            }

            return timer;
        }

        public async Task<TimeSpan> NextDeliveryDelayAsync(CancellationToken cancellationToken) =>
            await delays.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(ProviderGatewayFactory.HangGuard, cancellationToken);
    }

    private sealed record Timeline(StreamKey Stream, int IntervalMs, IReadOnlyList<Emission> Emissions, IReadOnlyList<Batch> Batches);

    private sealed record Emission(int AtMs, int Value);

    private sealed record Batch(int AtMs, string BatchSequence, IReadOnlyList<Observation> Observations);

    private sealed record Observation(string IngestionSequence, int Value, int ReceivedAtMs);
}
