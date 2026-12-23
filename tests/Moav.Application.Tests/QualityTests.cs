using System.Text.Json;
using Moav.Application.Ingestion;
using Moav.Contracts.Identity;
using Moav.Contracts.Quality;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests;

public class QualityTests
{
    [Fact]
    public void Only_an_explicit_new_session_can_rewind_its_origin()
    {
        const string second = "demo.other";
        var c = TestFixture.LoadCatalog();
        var f = new TestFixture(new IngestionOptions { DuplicateWindow = 2, DiagnosticCapacity = 1 }, c with
        {
            Sources = [.. c.Sources, c.Sources[0] with { ProviderId = second }],
            Entities = [.. c.Entities, c.Entities[0] with { ProviderId = second }],
            Reports = [.. c.Reports, c.Reports[0] with { ProviderId = second, Id = "other.overview" }],
            Signals = [.. c.Signals, c.Signals[0] with { ProviderId = second, Id = "other.level", ReportId = "other.overview" }],
        });
        var key = new StreamKey(TestFixture.ProviderId, "unit-a", "a.level");
        ProcessResult Send(string session, int seconds, string? id, long? generation = null,
            string entity = "unit-a", string? origin = null)
        {
            var time = TestFixture.Start.AddSeconds(seconds);
            var data = TestFixture.Make(entity, 7, time).Data;
            var report = new IncomingReport(origin ?? TestFixture.ProviderId, entity, origin == second ? "other.overview" : "a.overview", 1, data, time, session, id);
            return f.Processor.Process(new AdmittedReport(report, f.Time.GetUtcNow()) { SyntheticSessionGeneration = generation });
        }

        Send("old", 100, "a", 1);
        Send("old", 100, "a", entity: "unit-a2");
        Send("old", 100, "a", 1, origin: second);
        Assert.Equal(1, f.Processor.Counters.DuplicateWindowEvictions);
        Assert.Equal(ObservationFlags.OutOfOrder, Send("old", 1, "b").Report!.Flags);
        Assert.Equal(ObservationFlags.OutOfOrder, Send("old", 2, null).Report!.Flags);
        Assert.Equal(ObservationFlags.OutOfOrder, Send("unannounced", 200, null).Report!.Flags);
        Assert.Equal(1, f.Live.Query([key]).Single().Latest!.IngestionSequence);

        var restart = Send("new", 0, "a", 2);
        Assert.Equal(ObservationFlags.None, restart.Report!.Flags);
        Assert.All(restart.Signals, s => Assert.Equal(ObservationFlags.None, s.Flags));
        Assert.Equal(ObservationFlags.OutOfOrder, Send("old", 300, "c", 1).Report!.Flags);
        var late = Send("old", 301, null);
        Assert.All(late.Signals, s => Assert.Equal(ObservationFlags.OutOfOrder, s.Flags));
        Assert.Equal(late.Report!.IngestionSequence, f.Live.QueryDiagnostics(key).LastArrival!.IngestionSequence);
        Assert.Equal(restart.Report, f.Live.QueryReport(key.ProviderId, key.EntityId, "a.overview"));
        Assert.Equal(restart.Report.IngestionSequence, f.Live.Query([key]).Single().Latest!.IngestionSequence);
        Assert.Equal(ObservationFlags.None, Send("new", 1, "d", entity: "unit-a2").Report!.Flags);
        Assert.Equal(ObservationFlags.OutOfOrder, Send("old", 1, "d", origin: second).Report!.Flags);
        Assert.Equal(ObservationFlags.None, Send("old", 101, "e", origin: second).Report!.Flags);
    }

    [Fact]
    public void Invalid_start_cannot_switch_sessions_or_consume_an_identity()
    {
        var f = new TestFixture(new IngestionOptions { DiagnosticCapacity = 1, DuplicateWindow = 1 });
        var first = TestFixture.Make("unit-a", 1, TestFixture.Start, "first");
        f.Processor.Process(new AdmittedReport(first, TestFixture.Start) { SyntheticSessionGeneration = 1 });
        foreach (var json in new[] { "{}", """{"sampleLevel":"bad","available":true,"phase":"survey","readings":{"x":1}}""" })
        {
            var bad = new IncomingReport(first.ProviderId, first.EntityId, first.ReportId, 1, JsonElement.Parse(json),
                TestFixture.Start, "next", "second");
            Assert.False(f.Processor.Process(new AdmittedReport(bad, TestFixture.Start) { SyntheticSessionGeneration = 2 }).Accepted);
        }

        Assert.Equal(1, f.Diagnostics.Evicted);
        Assert.Equal(1, f.Live.CommittedSequence);
        Assert.Equal(0, f.Processor.Counters.DuplicateWindowEvictions);
        Assert.Equal(ObservationFlags.Duplicate, f.Processor.Process(first).Report!.Flags);
        var valid = TestFixture.Make("unit-a", 101, TestFixture.Start.AddMinutes(-1), "second", "next");
        var result = f.Processor.Process(new AdmittedReport(valid, TestFixture.Start) { SyntheticSessionGeneration = 2 });
        Assert.Equal(ObservationFlags.None, result.Report!.Flags);
        var level = result.Signals.Single(s => s.SignalId == "a.level");
        Assert.Equal(Validity.Valid, level.Validity);
        Assert.Equal(ObservationFlags.OutsideExpectedRange, level.Flags);
    }

    private sealed record Admission(string? Id, DateTimeOffset? Source, JsonElement Data);
    private sealed record Expected(long? Report, long? Signal, long? LastValid, long? LastArrival,
        DateTimeOffset? MeasurementReceipt, string? Availability, string Freshness);
    private sealed record Step(DateTimeOffset At, Admission? Admit, DateTimeOffset? Effective,
        string? ReportFlags, string? SignalFlags, Expected Expected);
    private sealed record Timeline(string ProviderId, string EntityId, string ReportId, string SignalId,
        string ValuePath, string TimestampPath, int StaleAfterMs, Step[] Steps);

    [Fact]
    public void Replay_quality_timeline_at_exact_receipt_times()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "quality", "timeline.json");
        var timeline = JsonSerializer.Deserialize<Timeline>(File.ReadAllText(path), JsonSerializerOptions.Web)!;
        var key = new StreamKey(timeline.ProviderId, timeline.EntityId, timeline.SignalId);
        var catalog = ReportValidationTests.PermissiveCatalog();
        var probe = catalog.Signals.Single(s => s.Id == key.Id) with
        {
            ValuePath = timeline.ValuePath,
            TimestampPath = timeline.TimestampPath,
            StaleAfterMs = timeline.StaleAfterMs,
        };
        var other = key with { Id = "a.untimed" };
        var f = new TestFixture(catalog: catalog with
        {
            Signals = [probe, probe with { Id = other.Id, StaleAfterMs = null }],
        });
        foreach (var step in timeline.Steps)
        {
            f.Time.SetUtcNow(step.At);
            if (step.Admit is { } input)
            {
                var result = f.Processor.Process(new IncomingReport(key.ProviderId, key.EntityId, timeline.ReportId,
                    1, input.Data, input.Source, "run", input.Id));
                Assert.True(result.Accepted, result.RejectionCode);
                var signal = result.Signals.Single(s => s.SignalId == key.Id);
                Assert.Equal(step.At, signal.ReceivedTimestamp);
                Assert.Equal(step.Effective, signal.EffectiveTimestamp);
                var signalFlags = Enum.Parse<ObservationFlags>(step.SignalFlags!);
                Assert.Equal(signalFlags.HasFlag(ObservationFlags.SourceTimeUnavailable) ? null : step.Effective, signal.SourceTimestamp);
                Assert.Equal(input.Source, result.Report!.SourceTimestamp);
                Assert.Equal(step.At, result.Report.ReceivedTimestamp);
                Assert.Equal(Enum.Parse<ObservationFlags>(step.ReportFlags!), result.Report.Flags);
                Assert.Equal(signalFlags, signal.Flags);
            }

            var expected = step.Expected;
            var state = f.Live.Query([key, other]);
            Assert.Equal(expected.Report, f.Live.QueryReport(key.ProviderId, key.EntityId, timeline.ReportId)?.IngestionSequence);
            Assert.Equal(expected.Signal, state[0].Latest?.IngestionSequence);
            Assert.Equal(expected.Availability, state[0].Latest?.Availability.ToString());
            Assert.Equal(expected.LastValid, state[0].LastValid?.IngestionSequence);
            Assert.Equal(expected.Freshness, state[0].Freshness.ToString());
            Assert.Equal(expected.MeasurementReceipt is null ? Freshness.NeverReceived : Freshness.Unknown, state[1].Freshness);
            var diagnostics = f.Live.QueryDiagnostics(key);
            Assert.Equal(expected.LastArrival, diagnostics.LastArrival?.IngestionSequence);
            Assert.Equal(expected.MeasurementReceipt, diagnostics.LastMeasurementReceived);
            Assert.Equal(expected.LastArrival, f.Live.QueryReportArrival(key.ProviderId, key.EntityId, timeline.ReportId)?.IngestionSequence);
        }
    }

    [Fact]
    public void Identity_conflicts_ignore_object_layout_but_preserve_array_order()
    {
        var f = new TestFixture(catalog: ReportValidationTests.PermissiveCatalog());
        var references = new HashSet<string>();
        void Admit(string json, string? id, bool duplicate)
        {
            var result = f.Processor.Process(new IncomingReport(TestFixture.ProviderId, "unit-a", "a.overview", 1,
                JsonElement.Parse(json), TestFixture.Start, "run", id));
            Assert.True(result.Accepted);
            Assert.True(references.Add(result.Report!.ObservationRef));
            Assert.Equal(duplicate, result.Report.Flags.HasFlag(ObservationFlags.Duplicate));
            Assert.All(result.Signals, s => Assert.Equal(result.Report.ObservationRef, s.ObservationRef));
        }

        const string original = """{"a":[{"x":1,"y":2},3],"b":true}""";
        foreach (var id in new[] { null, null, "", "", "one", "two" })
        {
            Admit(original, id, false);
        }

        Admit("""{ "b": true, "a": [ { "y":2, "x":1 }, 3 ] }""", "one", true);
        Assert.Empty(f.Diagnostics.Recent());
        Admit("""{"a":[3,{"x":1,"y":2}],"b":true}""", "one", true);
        Assert.Equal(IngestionCodes.IdentityConflict, Assert.Single(f.Diagnostics.Recent()).Code);
    }
}
