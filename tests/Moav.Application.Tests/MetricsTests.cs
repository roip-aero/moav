using System.Diagnostics.Metrics;
using Moav.Application.Ingestion;

namespace Moav.Application.Tests;

public class MetricsTests
{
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
                if (instrument.Meter.Name == IngestionMetrics.MeterName)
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
