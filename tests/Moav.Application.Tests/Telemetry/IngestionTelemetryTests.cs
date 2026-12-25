using System.Collections.Immutable;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Application.History.Recording;
using Moav.Application.Ingestion;

namespace Moav.Application.Tests.Telemetry;

/// <summary>Timing instruments of ingestion and recording on manually controlled time.</summary>
public sealed class IngestionTelemetryTests
{
    [Fact]
    public void Intake_extraction_and_queue_wait_are_measured_from_receipt()
    {
        var f = new TestFixture();
        using var metrics = new IngestionMetrics(null, () => 0);
        var processor = new IngestionProcessor(f.Catalog, f.Live, f.Time, f.Options, f.Diagnostics, "gw-t", metrics);
        var measured = new Dictionary<string, double>(StringComparer.Ordinal);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, owner) =>
            {
                if (ReferenceEquals(instrument.Meter, metrics.Meter))
                {
                    owner.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((i, v, _, _) => measured[i.Name] = measured.GetValueOrDefault(i.Name) + v);
        listener.SetMeasurementEventCallback<double>((i, v, _, _) => measured[i.Name] = measured.GetValueOrDefault(i.Name) + v);
        listener.Start();

        var admitted = new AdmittedReport(TestFixture.Make("unit-a", 1, TestFixture.Start), f.Time.GetUtcNow());
        f.Time.Advance(TimeSpan.FromSeconds(3));
        var result = processor.Process(admitted);

        Assert.Equal(1, measured["moav.ingestion.received"]);
        Assert.Equal(result.Signals.Count, measured["moav.ingestion.extracted"]);
        Assert.Equal(3, measured["moav.ingestion.queue.wait"]);
    }

    [Fact]
    public async Task Batch_duration_covers_the_storage_write()
    {
        var f = new TestFixture();
        var writer = new SlowWriter(f.Time, TimeSpan.FromSeconds(2));
        var durations = new List<TimeSpan>();
        var recorder = new HistoryRecorder(writer, f.Time, new(Capacity: 4, BatchSize: 1) { BatchWritten = durations.Add });
        var result = f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));

        recorder.Offer(new AcceptedOccurrence(result.Report!, result.Signals));
        await recorder.CompleteAsync(TestContext.Current.CancellationToken);

        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(durations));
    }

    private sealed class SlowWriter(FakeTimeProvider time, TimeSpan takes) : IHistoryWriter
    {
        public Task<StoragePosition> WriteBatchAsync(ImmutableArray<AcceptedOccurrence> batch, CancellationToken cancellationToken)
        {
            time.Advance(takes);
            return Task.FromResult(new StoragePosition("lineage", "1"));
        }
    }
}
