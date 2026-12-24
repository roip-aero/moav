using System.Text.Json;
using Moav.Application.Ingestion;
using Moav.Contracts.Identity;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;

namespace Moav.Application.Tests;

public class IngestionProcessorTests
{
    private static readonly StreamKey LevelA = new(TestFixture.ProviderId, "unit-a", "a.level");
    private static readonly StreamKey LevelA2 = new(TestFixture.ProviderId, "unit-a2", "a.level");

    public static TheoryData<string> ValidReports() => new(TestFixture.ReportNames("valid-"));

    public static TheoryData<string> InvalidReports() => new(TestFixture.ReportNames("invalid-"));

    [Fact]
    public void Source_scoped_reports_reject_even_declared_entities()
    {
        var catalog = TestFixture.LoadCatalog();
        var fixture = new TestFixture(catalog: catalog with { Reports = [catalog.Reports[0] with { EntityScoped = false }] });
        var result = fixture.Processor.Process(TestFixture.Report("valid-unit-a-1"));
        Assert.Equal(IngestionCodes.InvalidEntity, result.RejectionCode);
    }

    [Fact]
    public void Rejections_warn_once_per_minute_without_suppressing_diagnostics()
    {
        var f = new TestFixture();
        var warnings = new List<string>();
        var processor = new IngestionProcessor(f.Catalog, f.Live, f.Time, f.Options, f.Diagnostics, "gw-test",
            rejectionWarning: warnings.Add);
        var invalid = TestFixture.Report("invalid-wrong-type");
        processor.Process(invalid);
        f.Time.Advance(TimeSpan.FromSeconds(59));
        processor.Process(invalid);
        Assert.Equal([IngestionCodes.SchemaViolation], warnings);
        f.Time.Advance(TimeSpan.FromSeconds(1));
        processor.Process(invalid);
        Assert.Equal([IngestionCodes.SchemaViolation, IngestionCodes.SchemaViolation], warnings);
        Assert.Equal(3, f.Diagnostics.Total);
    }

    [Theory]
    [MemberData(nameof(ValidReports))]
    public void Valid_fixture_reports_extract_exactly_the_expected_signals(string name)
    {
        var f = new TestFixture();
        var result = f.Processor.Process(TestFixture.Report(name));
        Assert.True(result.Accepted, result.RejectionCode);

        using var expected = TestFixture.Expected();
        var items = expected.RootElement.GetProperty("valid").GetProperty(name).EnumerateArray().ToList();
        Assert.Equal(items.Count, result.Signals.Count);
        foreach (var item in items)
        {
            var signal = result.Signals.Single(s => s.SignalId == item.GetProperty("signalId").GetString());
            var availability = JsonSerializer.Deserialize<Availability>(item.GetProperty("availability").GetRawText(), MoavJson.Options);
            Assert.Equal(availability, signal.Availability);
            if (item.TryGetProperty("value", out var value))
            {
                Assert.True(signal.Value.HasValue, $"{name} {signal.SignalId} lacks a value");
                Assert.True(JsonElement.DeepEquals(value, signal.Value!.Value), $"{name} {signal.SignalId}");
            }
            else
            {
                Assert.Null(signal.Value);
            }

            if (item.TryGetProperty("flags", out var flags))
            {
                var expectedFlags = JsonSerializer.Deserialize<ObservationFlags>(flags.GetRawText(), MoavJson.Options);
                Assert.Equal(expectedFlags, signal.Flags & expectedFlags);
            }
        }
    }

    [Theory]
    [MemberData(nameof(InvalidReports))]
    public void Invalid_fixture_reports_are_rejected_atomically(string name)
    {
        var f = new TestFixture();
        f.Processor.Process(TestFixture.Report("valid-unit-a-1"));
        var before = f.Live.Query([LevelA]).Single();

        var result = f.Processor.Process(TestFixture.Report(name));

        Assert.False(result.Accepted);
        Assert.Equal(IngestionCodes.SchemaViolation, result.RejectionCode);
        Assert.Empty(result.Signals);
        Assert.Same(before.Latest, f.Live.Query([LevelA]).Single().Latest);
        Assert.Equal(1, f.Processor.Counters.Rejected);
        var diagnostic = Assert.Single(f.Diagnostics.Recent());
        Assert.Equal(IngestionCodes.SchemaViolation, diagnostic.Code);
        Assert.DoesNotContain("readings", diagnostic.Detail.Replace("/readings", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void Gateway_stamps_receipt_time_reference_and_monotonic_sequence()
    {
        var f = new TestFixture();
        var first = f.Processor.Process(TestFixture.Report("valid-unit-a-1"));
        f.Time.Advance(TimeSpan.FromMilliseconds(3));
        var second = f.Processor.Process(TestFixture.Report("valid-unit-a2-1"));

        Assert.Equal(TestFixture.Start, first.Report!.ReceivedTimestamp);
        Assert.Equal(TestFixture.Start.AddMilliseconds(3), second.Report!.ReceivedTimestamp);
        Assert.True(second.Report.IngestionSequence > first.Report.IngestionSequence);
        Assert.NotEqual(first.Report.ObservationRef, second.Report.ObservationRef);
        Assert.All(first.Signals, s => Assert.Equal(first.Report.ObservationRef, s.ObservationRef));
        Assert.Equal("gw-test", first.Report.GatewaySessionId);
        Assert.Equal("demo-a-r1", first.Report.CatalogRevision);
    }

    [Fact]
    public void Entities_keep_independent_current_state()
    {
        var f = new TestFixture();
        f.Processor.Process(TestFixture.Make("unit-a", 10, TestFixture.Start));
        f.Processor.Process(TestFixture.Make("unit-a2", 20, TestFixture.Start));
        f.Processor.Process(TestFixture.Make("unit-a", 11, TestFixture.Start.AddSeconds(1)));

        var states = f.Live.Query([LevelA, LevelA2]);
        Assert.Equal(11, states[0].Latest!.Value!.Value.GetInt32());
        Assert.Equal(20, states[1].Latest!.Value!.Value.GetInt32());
    }

    [Fact]
    public void Late_report_is_kept_flagged_and_does_not_roll_back()
    {
        var f = new TestFixture();
        f.Processor.Process(TestFixture.Make("unit-a", 10, TestFixture.Start.AddSeconds(5)));
        var late = f.Processor.Process(TestFixture.Make("unit-a", 3, TestFixture.Start));

        Assert.True(late.Accepted);
        Assert.All(late.Signals, s => Assert.True(s.Flags.HasFlag(ObservationFlags.OutOfOrder)));
        Assert.Equal(10, f.Live.Query([LevelA]).Single().Latest!.Value!.Value.GetInt32());
        Assert.Equal(4, f.Processor.Counters.OutOfOrder);
    }

    [Fact]
    public void Missing_source_time_falls_back_to_receipt_and_is_flagged()
    {
        var f = new TestFixture();
        f.Time.Advance(TimeSpan.FromSeconds(1));
        var result = f.Processor.Process(TestFixture.Report("valid-unit-a-no-source-time"));
        Assert.All(result.Signals, s =>
        {
            Assert.Null(s.SourceTimestamp);
            Assert.Equal(s.ReceivedTimestamp, s.EffectiveTimestamp);
            Assert.True(s.Flags.HasFlag(ObservationFlags.SourceTimeUnavailable));
        });
    }

    [Fact]
    public void Repeated_observation_identity_is_stored_as_duplicate_without_refreshing_state()
    {
        var f = new TestFixture();
        var report = TestFixture.Report("valid-unit-a-1");
        var first = f.Processor.Process(report);
        f.Time.Advance(TimeSpan.FromSeconds(10));
        var repeat = f.Processor.Process(report);

        Assert.True(repeat.Accepted);
        Assert.NotEqual(first.Report!.ObservationRef, repeat.Report!.ObservationRef);
        Assert.True(repeat.Report.Flags.HasFlag(ObservationFlags.Duplicate));
        var state = f.Live.Query([LevelA]).Single();
        Assert.Equal(first.Report.ObservationRef, state.Latest!.ObservationRef);
        Assert.Equal(Freshness.Stale, state.Freshness);
        Assert.Equal(1, f.Processor.Counters.Duplicates);
    }

    [Fact]
    public void Late_duplicate_carries_duplicate_and_out_of_order_flags_without_touching_state()
    {
        var f = new TestFixture();
        var early = TestFixture.Make("unit-a", 3, TestFixture.Start, "o1");
        f.Processor.Process(early);
        var current = f.Processor.Process(TestFixture.Make("unit-a", 10, TestFixture.Start.AddSeconds(5), "o2"));
        f.Time.Advance(TimeSpan.FromSeconds(3));

        var replay = f.Processor.Process(early);

        Assert.True(replay.Accepted);
        const ObservationFlags both = ObservationFlags.Duplicate | ObservationFlags.OutOfOrder;
        Assert.Equal(both, replay.Report!.Flags & both);
        Assert.All(replay.Signals, s => Assert.Equal(both, s.Flags & both));

        var state = f.Live.Query([LevelA]).Single();
        Assert.Equal(current.Report!.ObservationRef, state.Latest!.ObservationRef);
        Assert.Equal(current.Report.ObservationRef, f.Live.QueryReport(TestFixture.ProviderId, "unit-a", "a.overview")!.ObservationRef);

        // Freshness still counts from the current measurement's receipt: 3 s + 2.001 s exceeds the 5 s threshold.
        f.Time.Advance(TimeSpan.FromMilliseconds(2001));
        Assert.Equal(Freshness.Stale, f.Live.Query([LevelA]).Single().Freshness);
    }

    [Fact]
    public void Same_values_without_repeated_identity_are_not_duplicates()
    {
        var f = new TestFixture();
        f.Processor.Process(TestFixture.Make("unit-a", 5, TestFixture.Start, "o1"));
        var second = f.Processor.Process(TestFixture.Make("unit-a", 5, TestFixture.Start.AddSeconds(1), "o2"));
        Assert.False(second.Report!.Flags.HasFlag(ObservationFlags.Duplicate));
    }

    [Fact]
    public void Identity_conflict_is_flagged_duplicate_and_diagnosed()
    {
        var f = new TestFixture();
        f.Processor.Process(TestFixture.Make("unit-a", 5, TestFixture.Start, "o1"));
        var conflict = f.Processor.Process(TestFixture.Make("unit-a", 6, TestFixture.Start, "o1"));
        Assert.True(conflict.Report!.Flags.HasFlag(ObservationFlags.Duplicate));
        Assert.Equal(1, f.Processor.Counters.IdentityConflicts);
        Assert.Equal(IngestionCodes.IdentityConflict, Assert.Single(f.Diagnostics.Recent()).Code);
        Assert.Equal(5, f.Live.Query([LevelA]).Single().Latest!.Value!.Value.GetInt32());
    }

    [Fact]
    public void Explicit_null_makes_measurement_unavailable_and_keeps_last_valid()
    {
        var f = new TestFixture();
        f.Processor.Process(TestFixture.Make("unit-a", 5, TestFixture.Start, x: 2.5));
        f.Processor.Process(TestFixture.Make("unit-a", 6, TestFixture.Start.AddSeconds(1), x: null));
        var state = f.Live.Query([new StreamKey(TestFixture.ProviderId, "unit-a", "a.reading-x")]).Single();
        Assert.Equal(Availability.Null, state.Latest!.Availability);
        Assert.Equal(2.5, state.LastValid!.Value!.Value.GetDouble());
    }

    [Fact]
    public void Values_outside_expected_range_are_flagged_not_rejected()
    {
        var f = new TestFixture();
        var result = f.Processor.Process(TestFixture.Make("unit-a", 500, TestFixture.Start));
        Assert.True(result.Accepted);
        Assert.True(result.Signals.Single(s => s.SignalId == "a.level").Flags.HasFlag(ObservationFlags.OutsideExpectedRange));
    }

    [Fact]
    public void Freshness_follows_receipt_time_and_descriptor_threshold()
    {
        var f = new TestFixture();
        Assert.Equal(Freshness.NeverReceived, f.Live.Query([LevelA]).Single().Freshness);
        f.Processor.Process(TestFixture.Make("unit-a", 1, TestFixture.Start));
        f.Time.Advance(TimeSpan.FromMilliseconds(5000));
        Assert.Equal(Freshness.Fresh, f.Live.Query([LevelA]).Single().Freshness);
        f.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(Freshness.Stale, f.Live.Query([LevelA]).Single().Freshness);
    }

    [Theory]
    [InlineData("unknown-report")]
    [InlineData("missing-entity")]
    [InlineData("undeclared-entity")]
    [InlineData("schema-version")]
    [InlineData("too-large")]
    public void Structural_problems_are_rejected_with_codes(string problem)
    {
        var f = new TestFixture(new IngestionOptions { MaxReportBytes = 200 });
        var good = TestFixture.Make("unit-a", 1, TestFixture.Start);
        var report = problem switch
        {
            "unknown-report" => new Provider.Abstractions.IncomingReport(TestFixture.ProviderId, "unit-a", "a.unknown", 1, good.Data),
            "missing-entity" => new Provider.Abstractions.IncomingReport(TestFixture.ProviderId, null, "a.overview", 1, good.Data),
            "undeclared-entity" => new Provider.Abstractions.IncomingReport(TestFixture.ProviderId, "unit-z", "a.overview", 1, good.Data),
            "schema-version" => new Provider.Abstractions.IncomingReport(TestFixture.ProviderId, "unit-a", "a.overview", 2, good.Data),
            _ => new Provider.Abstractions.IncomingReport(TestFixture.ProviderId, "unit-a", "a.overview", 1,
                JsonDocument.Parse("{\"sampleLevel\":1,\"available\":true,\"phase\":\"idle\",\"readings\":{\"x\":1},\"pad\":\"" + new string('x', 300) + "\"}").RootElement),
        };

        var result = f.Processor.Process(report);
        Assert.False(result.Accepted);
        Assert.Equal(problem switch
        {
            "unknown-report" => IngestionCodes.UnknownReport,
            "missing-entity" or "undeclared-entity" => IngestionCodes.InvalidEntity,
            "schema-version" => IngestionCodes.SchemaVersionMismatch,
            _ => IngestionCodes.PayloadTooLarge,
        }, result.RejectionCode);
        Assert.Equal(0, f.Live.CommittedSequence);
    }
}
