using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.Ingestion;
using Moav.Contracts.Identity;
using Moav.Contracts.Quality;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests;

public class StateAndAdmissionTests
{
    private static readonly StreamKey LevelA = new(TestFixture.ProviderId, "unit-a", "a.level");
    private static readonly StreamKey ReadingY = new(TestFixture.ProviderId, "unit-a", "a.reading-y");

    [Theory]
    [InlineData("""{"note":"ok","\uD800":1}""")]
    [InlineData("""{"nested":["\uDC00"]}""")]
    public async Task Malformed_json_string_is_rejected_without_stopping_ordered_ingestion(string malformed)
    {
        var catalog = TestFixture.ExtendedCatalog();
        var f = new TestFixture(catalog: catalog with
        {
            Schemas = [catalog.Schemas[0], catalog.Schemas[^1] with { Schema = JsonElement.Parse("""{"type":"object"}""") }],
        });
        var channel = new IngestionChannel(f.Options);
        foreach (var json in new[] { malformed, """{"note":"ok"}""" })
        {
            using var data = JsonDocument.Parse(json);
            var report = new IncomingReport(TestFixture.ProviderId, "unit-a", "a.status", 1, data.RootElement,
                TestFixture.Start, "session", "same-id");
            Assert.True(channel.Writer.TryWrite(new(report, TestFixture.Start)));
        }

        channel.Writer.Complete();
        await f.Processor.RunAsync(channel.Reader, TestContext.Current.CancellationToken);

        Assert.Equal(new IngestionCounters(1, 1, 0, 0, 0, 0), f.Processor.Counters);
        Assert.Equal(IngestionCodes.InvalidValue, Assert.Single(f.Diagnostics.Recent()).Code);
        Assert.Equal(2, f.Live.QueryReport(TestFixture.ProviderId, "unit-a", "a.status")!.IngestionSequence);
    }

    [Fact]
    public void Confirming_a_fenced_duplicate_advances_the_session_without_applying_the_duplicate()
    {
        var f = new TestFixture();
        var old = TestFixture.Make("unit-a", 1, TestFixture.Start, "first", "old");
        var early = TestFixture.Make("unit-a", 2, TestFixture.Start.AddHours(-1), "first", "new");
        var initial = f.Processor.Process(new AdmittedReport(old, TestFixture.Start) { SyntheticSessionGeneration = 1 });
        Assert.Equal(ObservationFlags.OutOfOrder, f.Processor.Process(early).Report!.Flags);

        var confirmed = f.Processor.Process(new AdmittedReport(early, TestFixture.Start) { SyntheticSessionGeneration = 2 });
        Assert.True(confirmed.Report!.Flags.HasFlag(ObservationFlags.Duplicate));
        Assert.Equal(initial.Report, f.Live.QueryReport(old.ProviderId, old.EntityId, old.ReportId));
        Assert.Equal(1, Assert.Single(f.Live.Query([LevelA])).Latest!.IngestionSequence);

        var next = f.Processor.Process(TestFixture.Make("unit-a", 3, TestFixture.Start.AddMinutes(-59), "second", "new"));
        Assert.Equal(ObservationFlags.None, next.Report!.Flags);
        Assert.Equal(next.Report, f.Live.QueryReport(old.ProviderId, old.EntityId, old.ReportId));
        Assert.Equal(4, Assert.Single(f.Live.Query([LevelA])).Latest!.IngestionSequence);
    }

    [Fact]
    public async Task Receipt_time_is_stamped_at_admission_not_at_dequeue()
    {
        var f = new TestFixture();
        var channel = new IngestionChannel(f.Options);
        var source = new TimedSource(f.Time, TimeSpan.FromSeconds(1),
            TestFixture.Make("unit-a", 1, TestFixture.Start, "o1"),
            TestFixture.Make("unit-a", 2, TestFixture.Start.AddSeconds(1), "o2"));

        await ReportPump.RunAsync(source, channel.Writer, f.Time, TestContext.Current.CancellationToken);
        channel.Writer.Complete();

        // Both reports wait in the channel while gateway time moves on.
        f.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.True(channel.Reader.TryRead(out var first));
        var processed = f.Processor.Process(first);
        await f.Processor.RunAsync(channel.Reader, TestContext.Current.CancellationToken);

        Assert.Equal(TestFixture.Start, first.ReceivedAt);
        Assert.Equal(TestFixture.Start, processed.Report!.ReceivedTimestamp);
        Assert.All(processed.Signals, s => Assert.Equal(TestFixture.Start, s.ReceivedTimestamp));
        Assert.Equal(1, processed.Report.IngestionSequence);

        var second = f.Live.QueryReport(TestFixture.ProviderId, "unit-a", "a.overview")!;
        Assert.Equal(TestFixture.Start.AddSeconds(1), second.ReceivedTimestamp);
        Assert.Equal(2, second.IngestionSequence);
        Assert.Equal(TestFixture.Start.AddSeconds(1), f.Live.Query([LevelA]).Single().Latest!.ReceivedTimestamp);
    }

    [Fact]
    public void Measurement_goes_stale_while_reports_keep_omitting_it()
    {
        var f = new TestFixture(catalog: TestFixture.ExtendedCatalog());
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start, y: 7));
        for (var i = 1; i <= 10; i++)
        {
            f.Time.Advance(TimeSpan.FromSeconds(1));
            f.Processor.Process(TestFixture.Make("unit-a", 1, f.Time.GetUtcNow()));
            var states = f.Live.Query([ReadingY, LevelA]);
            Assert.Equal(Availability.Absent, states[0].Latest!.Availability);
            Assert.Equal(7, states[0].LastValid!.Value!.Value.GetDouble());
            Assert.Equal(i <= 5 ? Freshness.Fresh : Freshness.Stale, states[0].Freshness);
            Assert.Equal(Freshness.Fresh, states[1].Freshness);
        }
    }

    [Fact]
    public void Absent_only_stream_has_never_received_a_measurement()
    {
        var f = new TestFixture(catalog: TestFixture.ExtendedCatalog());
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        Assert.Equal(Freshness.NeverReceived, f.Live.Query([ReadingY]).Single().Freshness);
    }

    [Fact]
    public void Report_state_keeps_the_latest_eligible_occurrence()
    {
        var f = new TestFixture();
        var first = f.Processor.Process(TestFixture.Make("unit-a", 10, TestFixture.Start.AddSeconds(5), "o1"));
        Assert.Same(first.Report, f.Live.QueryReport(TestFixture.ProviderId, "unit-a", "a.overview"));

        var late = f.Processor.Process(TestFixture.Make("unit-a", 3, TestFixture.Start, "o2"));
        Assert.True(late.Report!.Flags.HasFlag(ObservationFlags.OutOfOrder));
        Assert.Equal(first.Report!.ObservationRef, f.Live.QueryReport(TestFixture.ProviderId, "unit-a", "a.overview")!.ObservationRef);

        f.Time.Advance(TimeSpan.FromSeconds(10));
        var duplicate = f.Processor.Process(TestFixture.Make("unit-a", 10, TestFixture.Start.AddSeconds(5), "o1"));
        Assert.True(duplicate.Report!.Flags.HasFlag(ObservationFlags.Duplicate));
        Assert.Equal(first.Report.ObservationRef, f.Live.QueryReport(TestFixture.ProviderId, "unit-a", "a.overview")!.ObservationRef);

        var newer = f.Processor.Process(TestFixture.Make("unit-a", 11, TestFixture.Start.AddSeconds(6), "o3"));
        Assert.Equal(newer.Report!.ObservationRef, f.Live.QueryReport(TestFixture.ProviderId, "unit-a", "a.overview")!.ObservationRef);
        Assert.Null(f.Live.QueryReport(TestFixture.ProviderId, "unit-a2", "a.overview"));
    }

    [Fact]
    public void Report_declaring_no_signals_maintains_report_state()
    {
        var f = new TestFixture(catalog: TestFixture.ExtendedCatalog());
        using var doc = System.Text.Json.JsonDocument.Parse("""{"note":"ok"}""");
        var result = f.Processor.Process(new IncomingReport(TestFixture.ProviderId, "unit-a", "a.status", 1, doc.RootElement, TestFixture.Start, "run-1", "s1"));

        Assert.True(result.Accepted, result.RejectionCode);
        Assert.Empty(result.Signals);
        Assert.Equal(1, f.Live.CommittedSequence);
        var state = f.Live.QueryReport(TestFixture.ProviderId, "unit-a", "a.status");
        Assert.Equal(result.Report!.ObservationRef, state!.ObservationRef);
        Assert.Equal("ok", state.Data.GetProperty("note").GetString());
    }

    [Fact]
    public void Diagnostics_bound_identifiers_and_evict_oldest()
    {
        var diagnostics = new IngestionDiagnostics(2);
        var huge = new string('x', 5_000);
        for (var i = 0; i < 3; i++)
        {
            diagnostics.Record(new IngestionDiagnostic(TestFixture.Start.AddSeconds(i), "CODE", huge, huge, huge, huge, huge));
        }

        var recent = diagnostics.Recent();
        Assert.Equal(3, diagnostics.Total);
        Assert.Equal([TestFixture.Start.AddSeconds(1), TestFixture.Start.AddSeconds(2)], recent.Select(d => d.At));
        Assert.All(recent, d =>
        {
            Assert.Equal(IngestionDiagnostics.MaxFieldLength, d.ProviderId.Length);
            Assert.Equal(IngestionDiagnostics.MaxFieldLength, d.ReportId.Length);
            Assert.Equal(IngestionDiagnostics.MaxFieldLength, d.EntityId!.Length);
            Assert.Equal(IngestionDiagnostics.MaxFieldLength, d.ObservationId!.Length);
            Assert.Equal(IngestionDiagnostics.MaxFieldLength, d.Detail.Length);
        });
    }

    [Fact]
    public void Oversized_incoming_identifiers_are_truncated_in_diagnostics()
    {
        var f = new TestFixture();
        var good = TestFixture.Make("unit-a", 1, TestFixture.Start);
        var huge = "p." + new string('q', 10_000);
        f.Processor.Process(new IncomingReport(huge, "unit-" + new string('e', 10_000), "r." + new string('r', 10_000), 1, good.Data,
            TestFixture.Start, "run-1", new string('o', 10_000)));

        var diagnostic = Assert.Single(f.Diagnostics.Recent());
        Assert.Equal(IngestionCodes.UnknownReport, diagnostic.Code);
        Assert.True(diagnostic.ProviderId.Length <= 256 && diagnostic.ReportId.Length <= 256);
        Assert.True(diagnostic.EntityId!.Length <= 256 && diagnostic.ObservationId!.Length <= 256 && diagnostic.Detail.Length <= 256);
    }

    [Fact]
    public void Undeclared_providers_share_one_metric_label()
    {
        var f = new TestFixture();
        using var metrics = new IngestionMetrics(null, () => 0);
        var processor = new IngestionProcessor(f.Catalog, f.Live, f.Time, f.Options, f.Diagnostics, "gw-m", metrics);
        var labels = new HashSet<string?>();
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
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "moav.provider")
                {
                    labels.Add((string?)tag.Value);
                }
            }
        });
        listener.Start();

        var good = TestFixture.Make("unit-a", 1, TestFixture.Start);
        for (var i = 0; i < 50; i++)
        {
            processor.Process(new IncomingReport($"rogue.source-{i}", "unit-a", "a.overview", 1, good.Data));
        }

        processor.Process(good);

        Assert.Equal(new HashSet<string?> { IngestionMetrics.UnknownProvider, TestFixture.ProviderId }, labels);
    }

    /// <summary>Yields reports, advancing fake time by <paramref name="step"/> after each one is taken.</summary>
    private sealed class TimedSource(FakeTimeProvider time, TimeSpan step, params IncomingReport[] reports) : IReportSource
    {
        public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var report in reports)
            {
                await Task.Yield();
                yield return report;
                time.Advance(step);
            }
        }
    }
}
