using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Provider.Abstractions;

namespace Moav.Provider.GroundStation.Tests;

public sealed class AnomalyTests
{
    [Theory]
    [InlineData("burst", 1, 5, 0)]
    [InlineData("duplicate", 2, 4, 1)]
    [InlineData("malformed", 3, 3, 0)]
    public async Task Stop_suppresses_only_unbuffered_occurrences(string scenario, int steps, int attempted, int duplicates)
    {
        await using var h = await Harness.StartedAsync(bufferCapacity: 1);
        await h.RunAsync("station.sim.pause");
        await h.RunAsync("station.sim.scenario", new { scenario });
        await h.RunAsync("station.sim.step", new { count = steps });
        await h.NextAsync();
        await Harness.EventuallyAsync(() => h.Counts.Attempted == attempted && h.Counts.Emitted >= 2);
        await h.Provider.StopAsync(Harness.Token);
        await h.NextAsync();
        Assert.False(await h.MoveNext());
        Assert.Equal(new SyntheticCounts(h.Provider.ProviderId, attempted, attempted - 2, 2, duplicates, 0,
            scenario == "malformed" ? 2 : 0), h.Counts);
    }

    [Fact]
    public async Task Suppress_field_removes_the_optional_view_count()
    {
        await using var harness = await SelectAsync("suppress-field");
        var report = (await harness.RunPeriodsAsync(1))[0];

        Assert.False(report.Data.TryGetProperty("openViews", out _));
        Assert.Null(await ValidateAsync(harness, report));
    }

    [Fact]
    public async Task Null_is_permitted_by_the_schema()
    {
        await using var harness = await SelectAsync("null");
        var report = (await harness.RunPeriodsAsync(1))[0];

        Assert.Equal(JsonValueKind.Null, report.Data.GetProperty("queueDepth").ValueKind);
        Assert.Null(await ValidateAsync(harness, report));
    }

    [Fact]
    public async Task Out_of_range_depth_stays_schema_valid()
    {
        await using var harness = await SelectAsync("out-of-range");
        var report = (await harness.RunPeriodsAsync(1))[0];

        Assert.Equal(9999, report.Data.GetProperty("queueDepth").GetInt32());
        Assert.Null(await ValidateAsync(harness, report));
    }

    [Fact]
    public async Task Malformed_depth_fails_the_schema()
    {
        await using var harness = await SelectAsync("malformed");
        var report = (await harness.RunPeriodsAsync(1))[0];

        Assert.Equal(JsonValueKind.String, report.Data.GetProperty("queueDepth").ValueKind);
        Assert.NotNull(await ValidateAsync(harness, report));
        Assert.Equal(1, harness.Counts.Malformed);
    }

    [Fact]
    public async Task Missing_source_time_is_omitted()
    {
        await using var harness = await SelectAsync("no-source-time");
        var report = (await harness.RunPeriodsAsync(1))[0];

        Assert.Null(report.SourceTimestamp);
    }

    [Fact]
    public async Task Duplicate_repeats_the_observation()
    {
        await using var harness = await SelectAsync("duplicate");
        var report = (await harness.RunPeriodsAsync(1))[0];

        var repeat = await harness.NextAsync();

        Assert.Equal(report.ObservationId, repeat.ObservationId);
        Assert.Equal(report.SourceSessionId, repeat.SourceSessionId);
        Assert.Equal(new SyntheticCounts("demo.station", 2, 0, 2, 1, 0, 0), harness.Counts);
    }

    [Fact]
    public async Task Burst_emits_five_occurrences_at_once()
    {
        await using var harness = await SelectAsync("burst");
        harness.Clock.Advance(harness.Provider.Period);

        var reports = await harness.TakeAsync(5);

        Assert.Equal(
            ["station-1", "station-1~1", "station-1~2", "station-1~3", "station-1~4"],
            reports.Select(r => r.ObservationId));
    }

    [Fact]
    public async Task Late_delivers_an_older_observation_after_a_newer_one()
    {
        await using var harness = await Harness.StartedAsync();
        await harness.ControlAsync("station.sim.pause");
        await harness.StepScenarioAsync("late", steps: 3, attemptedAfter: 3);

        var reports = await harness.TakeAsync(3);

        Assert.Equal(["station-2", "station-1", "station-3"], reports.Select(r => r.ObservationId));
        Assert.Equal(1, harness.Counts.Delayed);
    }

    private static async Task<Harness> SelectAsync(string scenario)
    {
        var harness = await Harness.StartedAsync();
        await harness.ControlAsync("station.sim.scenario", new { scenario });
        return harness;
    }

    private static async Task<string?> ValidateAsync(Harness harness, IncomingReport report)
    {
        var catalog = CatalogCompiler.Compile(await harness.Provider.LoadCatalogAsync(Harness.Token), "test.adapter");
        Assert.True(catalog.TryGetReport(report.ProviderId, report.ReportId, out var plan));
        return plan.Schema.Validate(report.Data);
    }
}
