using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Moav.Application.Ingestion;
using Moav.Contracts.Identity;
using Moav.Contracts.Subscriptions;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class IsolatedQueueMetrics;

[Collection<IsolatedQueueMetrics>]
public class MetricsTests
{
    [Fact]
    public async Task Queue_metrics_count_only_blocked_writes_and_separate_overflow_from_shutdown()
    {
        var counts = new Dictionary<string, long>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, owner) =>
            {
                if (instrument.Meter.Name == IngestionMetrics.MeterName)
                {
                    owner.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            counts[instrument.Name] = counts.GetValueOrDefault(instrument.Name) + value);
        listener.Start();

        var f = new TestFixture(new IngestionOptions { ChannelCapacity = 1, SubscriptionQueueCapacity = 1 });
        var channel = new IngestionChannel(f.Options);
        var pump = ReportPump.RunAsync(new ImmediateSource(), channel.Writer, f.Time, TestContext.Current.CancellationToken);
        Assert.False(pump.IsCompleted);
        Assert.True(channel.Reader.TryRead(out _));
        await pump;

        var key = new StreamKey(TestFixture.ProviderId, "unit-a", "a.level");
        var subscription = f.Live.Subscribe("c1", new SubscribeSignalsRequest("s1", [key], DeliveryMode.EveryObservation)).Subscription!;
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        f.Processor.Process(TestFixture.Make("unit-a", 2, TestFixture.Start.AddSeconds(1)));
        subscription.Seal();
        f.Live.Unsubscribe(subscription);

        Assert.Equal(1, counts.GetValueOrDefault("moav.ingestion.queue.producer_waits"));
        Assert.Equal(1, counts.GetValueOrDefault("moav.subscription.queue.overflow"));
        Assert.Equal(1, counts.GetValueOrDefault("moav.subscription.queue.shutdown"));
        Assert.Equal(1, counts.GetValueOrDefault("moav.subscription.queue.discarded"));
    }

    private sealed class ImmediateSource : IReportSource
    {
        public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return TestFixture.Make("unit-a", 1, TestFixture.Start);
            yield return TestFixture.Make("unit-a", 2, TestFixture.Start);
        }
    }

    private static readonly string[] AllowedTags = ["moav.provider", "moav.outcome", "moav.reason"];

    [Fact]
    public void Ingestion_meter_reports_queue_depth_and_outcomes_with_bounded_labels()
    {
        var f = new TestFixture();
        var channel = new IngestionChannel(new IngestionOptions { ChannelCapacity = 4 });
        channel.Writer.TryWrite(new AdmittedReport(TestFixture.Make("unit-a", 1, TestFixture.Start), TestFixture.Start));
        channel.Writer.TryWrite(new AdmittedReport(TestFixture.Make("unit-a", 2, TestFixture.Start), TestFixture.Start));
        using var metrics = new IngestionMetrics(null, () => channel.Depth);
        var processor = new IngestionProcessor(f.Catalog, f.Live, f.Time, f.Options, f.Diagnostics, "gw-m", metrics);

        var measurements = new List<(string Name, long Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter, metrics.Meter))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((i, v, tags, _) => measurements.Add((i.Name, v, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
        listener.SetMeasurementEventCallback<int>((i, v, tags, _) => measurements.Add((i.Name, v, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
        listener.Start();

        processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        processor.Process(TestFixture.Make("unit-z", 1, TestFixture.Start));
        listener.RecordObservableInstruments();

        Assert.Contains(measurements, m => m.Name == "moav.ingestion.queue.depth" && m.Value == 2);
        Assert.Contains(measurements, m => m.Name == "moav.ingestion.reports" && (string?)m.Tags["moav.outcome"] == "accepted");
        Assert.Contains(measurements, m => m.Name == "moav.ingestion.reports" && (string?)m.Tags.GetValueOrDefault("moav.reason") == IngestionCodes.InvalidEntity);
        Assert.All(measurements.SelectMany(m => m.Tags.Keys), key => Assert.Contains(key, AllowedTags));
    }
}
