using System.Text.Json;
using Corvus.Json;
using Moav.Provider.Abstractions;
using CorvusSchema = Corvus.Json.Validator.JsonSchema;

namespace Moav.Provider.SyntheticUavA.Tests;

public sealed class GenerationTests
{
    private static async Task<CorvusSchema> SchemaAsync(IMetadataProvider provider)
    {
        var catalog = await provider.LoadCatalogAsync(Harness.Token);
        var schema = Assert.Single(catalog.Schemas);
        return CorvusSchema.FromText(schema.Schema.GetRawText(), "urn:moav:schema:demo.uav-a:a.overview:1");
    }

    [Fact]
    public async Task Every_generated_report_validates_against_the_fixture_schema()
    {
        await using var harness = await Harness.StartedAsync(seed: 7);
        var schema = await SchemaAsync(harness.Provider);

        var reports = await harness.RunPeriodsAsync(300);

        Assert.Equal(600, reports.Count);
        var sessionId = harness.Provider.CurrentSessionId;
        Assert.NotNull(sessionId);
        foreach (var report in reports)
        {
            var result = schema.Validate(report.Data, ValidationLevel.Detailed);
            Assert.True(result.IsValid, $"{report.ObservationId}: {JsonSerializer.Serialize(report.Data)}");
            Assert.Equal("demo.uav-a", report.ProviderId);
            Assert.Equal("a.overview", report.ReportId);
            Assert.Equal(1, report.SchemaVersion);
            Assert.Equal(sessionId, report.SourceSessionId);
            Assert.NotNull(report.SourceTimestamp);
        }

        Assert.Equal(300, reports.Count(r => r.EntityId == "unit-a"));
        Assert.Equal(300, reports.Count(r => r.EntityId == "unit-a2"));
    }

    [Fact]
    public async Task Generated_values_cover_every_shape_and_stay_mostly_within_the_expected_range()
    {
        await using var harness = await Harness.StartedAsync(seed: 7);

        var reports = await harness.RunPeriodsAsync(300);

        var levels = reports.Select(r => r.Data.GetProperty("sampleLevel").GetInt32()).ToList();
        Assert.All(levels, level => Assert.InRange(level, 0, 1000));
        Assert.True(levels.Count(level => level <= 100) >= levels.Count * 0.95, "sampleLevel must stay mostly within 0..100.");
        Assert.True(levels.Distinct().Count() > 20, "sampleLevel must walk.");

        var phases = reports.Select(r => r.Data.GetProperty("phase").GetString()).ToHashSet();
        Assert.Equal(["idle", "return", "survey"], phases.Order(StringComparer.Ordinal));

        var available = reports.Select(r => r.Data.GetProperty("available").GetBoolean()).ToList();
        Assert.Contains(true, available);
        Assert.Contains(false, available);

        foreach (var report in reports)
        {
            var x = report.Data.GetProperty("readings").GetProperty("x");
            var isAvailable = report.Data.GetProperty("available").GetBoolean();
            Assert.Equal(isAvailable ? JsonValueKind.Number : JsonValueKind.Null, x.ValueKind);
            Assert.Equal(JsonValueKind.Number, report.Data.GetProperty("readings").GetProperty("y").ValueKind);
        }

        Assert.Contains(reports, r => r.Data.GetProperty("readings").GetProperty("x").ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Phase_cycles_deterministically_per_entity()
    {
        await using var harness = await Harness.StartedAsync(seed: 7);

        var reports = await harness.RunPeriodsAsync(60);

        foreach (var entity in new[] { "unit-a", "unit-a2" })
        {
            var phases = reports.Where(r => r.EntityId == entity).Select(r => r.Data.GetProperty("phase").GetString()).ToList();
            Assert.Equal(phases.Take(30), phases.Skip(30));
            Assert.Equal(6, phases.Take(30).Count(p => p == "idle"));
            Assert.Equal(18, phases.Take(30).Count(p => p == "survey"));
            Assert.Equal(6, phases.Take(30).Count(p => p == "return"));
        }
    }

    [Fact]
    public async Task Same_seed_and_same_time_advances_reproduce_identical_sequences()
    {
        await using var first = await Harness.StartedAsync(seed: 11);
        await using var second = await Harness.StartedAsync(seed: 11);

        var a = (await first.RunPeriodsAsync(100)).Select(Harness.Describe).ToList();
        var b = (await second.RunPeriodsAsync(100)).Select(Harness.Describe).ToList();

        Assert.Equal(a, b);
    }

    [Fact]
    public async Task Different_seeds_produce_different_data()
    {
        await using var first = await Harness.StartedAsync(seed: 11);
        await using var second = await Harness.StartedAsync(seed: 12);

        var a = (await first.RunPeriodsAsync(50)).Select(r => JsonSerializer.Serialize(r.Data)).ToList();
        var b = (await second.RunPeriodsAsync(50)).Select(r => JsonSerializer.Serialize(r.Data)).ToList();

        Assert.NotEqual(a, b);
    }

    [Fact]
    public async Task Entities_have_independent_streams_and_identities()
    {
        await using var harness = await Harness.StartedAsync(seed: 7);

        var reports = await harness.RunPeriodsAsync(50);

        var unitA = reports.Where(r => r.EntityId == "unit-a").ToList();
        var unitA2 = reports.Where(r => r.EntityId == "unit-a2").ToList();
        Assert.Equal(Enumerable.Range(1, 50).Select(n => $"unit-a-{n}"), unitA.Select(r => r.ObservationId));
        Assert.Equal(Enumerable.Range(1, 50).Select(n => $"unit-a2-{n}"), unitA2.Select(r => r.ObservationId));
        Assert.NotEqual(
            unitA.Select(r => r.Data.GetProperty("sampleLevel").GetInt32()),
            unitA2.Select(r => r.Data.GetProperty("sampleLevel").GetInt32()));
        Assert.Equal(reports.Count, reports.Select(r => r.ObservationId).Distinct().Count());
    }

    [Fact]
    public async Task Source_timestamps_follow_the_period_grid_from_the_session_start()
    {
        await using var harness = await Harness.StartedAsync(seed: 7);

        var reports = await harness.RunPeriodsAsync(5);

        var expected = Enumerable.Range(1, 5).SelectMany(n => Enumerable.Repeat(Harness.Epoch.AddSeconds(n), 2));
        Assert.Equal(expected, reports.Select(r => r.SourceTimestamp!.Value));
    }

    [Fact]
    public async Task Interval_override_changes_the_period()
    {
        await using var harness = await Harness.StartedAsync(seed: 7, intervalMs: 250);

        Assert.Equal(TimeSpan.FromMilliseconds(250), harness.Provider.Period);
        var reports = await harness.RunPeriodsAsync(4);

        Assert.Equal(Harness.Epoch.AddMilliseconds(1000), reports[^1].SourceTimestamp);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(249));
        Assert.Equal(8, harness.Provider.Statistics.Emitted);
    }

    [Fact]
    public async Task No_report_is_produced_before_a_full_period_elapses()
    {
        await using var harness = await Harness.StartedAsync(seed: 7);

        harness.Clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(0, harness.Provider.Statistics.Emitted);

        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, harness.Provider.Statistics.Emitted);
    }

    [Fact]
    public async Task A_late_tick_catches_up_every_missed_slot_in_order()
    {
        await using var harness = await Harness.StartedAsync(seed: 7);

        harness.Clock.Advance(TimeSpan.FromMilliseconds(3500));
        var reports = await harness.TakeAsync(6);

        Assert.Equal(6, harness.Provider.Statistics.Emitted);
        Assert.Equal(Harness.SlotOrder(1, 3), reports.Select(Harness.Slot));

        // Slot 4 is not produced before it is due.
        harness.Clock.Advance(TimeSpan.FromMilliseconds(499));
        Assert.Equal(6, harness.Provider.Statistics.Emitted);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        var next = await harness.TakeAsync(2);
        Assert.Equal(Harness.SlotOrder(4, 1), next.Select(Harness.Slot));
    }

    [Fact]
    public async Task Golden_sequence_is_stable_across_processes()
    {
        // Pins the generator algorithm: a per-process randomized hash (string.GetHashCode) or a runtime-dependent
        // System.Random would break this test between runs or runtime versions.
        await using var harness = await Harness.StartedAsync(seed: 42);

        var reports = await harness.RunPeriodsAsync(2);

        Assert.Equal(Golden, reports.Select(Harness.Describe));
    }

    private static readonly string[] Golden =
    [
        """unit-a|unit-a-1|2026-01-01T00:00:01.0000000+00:00|{"sampleLevel":50,"available":true,"phase":"survey","readings":{"x":18.048,"y":-10.42}}""",
        """unit-a2|unit-a2-1|2026-01-01T00:00:01.0000000+00:00|{"sampleLevel":50,"available":true,"phase":"idle","readings":{"x":1.625,"y":6.593}}""",
        """unit-a|unit-a-2|2026-01-01T00:00:02.0000000+00:00|{"sampleLevel":53,"available":true,"phase":"survey","readings":{"x":14.175,"y":-15.277}}""",
        """unit-a2|unit-a2-2|2026-01-01T00:00:02.0000000+00:00|{"sampleLevel":52,"available":true,"phase":"idle","readings":{"x":3.155,"y":6.012}}""",
    ];
}
