using System.Text.Json;
using Moav.Application;
using Moav.Application.Catalog;
using Moav.Application.Ingestion;
using Moav.Application.Live;
using Moav.Contracts.Quality;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA.Tests;

public sealed class SimulationScenarioTests
{
    [Fact]
    public async Task Stopping_a_blocked_burst_counts_only_buffered_reports()
    {
        await using var h = await SimulationHarness.StartedAsync(paused: true, capacity: 1);
        await h.ScenarioAsync("burst");
        await h.StepAsync();
        await h.NextAsync();
        using var guard = new CancellationTokenSource(Harness.Guard);
        while (h.Provider.Statistics.Emitted < 2)
        {
            await Task.Delay(1, guard.Token);
        }

        await h.Provider.StopAsync(Harness.Token);
        await h.NextAsync();
        Assert.False(await h.MoveNext());
        Assert.Equal((5, 2, 3), (h.Counts.Attempted, h.Counts.Emitted, h.Counts.Suppressed));
    }

    [Fact]
    public async Task Resume_preserves_steps_queued_behind_a_full_buffer()
    {
        await using var h = await SimulationHarness.StartedAsync(paused: true, capacity: 1);
        await h.StepAsync(2);
        await h.ProcessedAsync(2);
        await h.StepAsync(3);
        await h.ControlAsync("resume");
        var reports = await h.TakeAsync(5);
        Assert.Equal([1, 2, 3, 4, 5], reports.Select(r => (r.SourceTimestamp!.Value - Harness.Epoch).TotalSeconds));
    }

    [Fact]
    public async Task Five_second_late_window_preserves_history_without_rolling_back_current()
    {
        await using var h = await SimulationHarness.StartedAsync(paused: true, interval: 5000);
        await h.ScenarioAsync("late");
        await h.StepAsync(3);
        await h.ProcessedAsync(3);
        Assert.Equal(1, h.Counts.Delayed);
        var reports = await h.TakeAsync(3);
        Assert.Equal([10, 15, 5], reports.Select(r => (r.SourceTimestamp!.Value - Harness.Epoch).TotalSeconds));
        var catalog = CatalogCompiler.Compile(await h.Provider.LoadCatalogAsync(Harness.Token), "test.adapter");
        var options = new IngestionOptions();
        var live = new LiveState(catalog, h.Clock, options);
        var processor = new IngestionProcessor(catalog, live, h.Clock, options, new IngestionDiagnostics(6), "test");
        var results = reports.Select(processor.Process).ToArray();
        Assert.Equal(ObservationFlags.OutOfOrder, results[2].Report!.Flags);
        Assert.Equal(results[1].Report, live.QueryReport("demo.uav-a", "unit-a", "a.overview"));
    }

    [Fact]
    public async Task Normal_reports_are_complete()
    {
        var report = Assert.Single(await RunAsync("normal", 1, 1));

        Assert.Equal(("demo.uav-a", "unit-a", "a.overview"), (report.ProviderId, report.EntityId, report.ReportId));
        Assert.Equal(Harness.Epoch.AddSeconds(1), report.SourceTimestamp);
        Assert.InRange(report.Data.GetProperty("sampleLevel").GetInt32(), 0, 100);
        Assert.Equal(JsonValueKind.Number, Reading(report).GetProperty("x").ValueKind);
        Assert.Contains(report.Data.GetProperty("phase").GetString(), (string[])["idle", "survey", "return"]);
    }

    [Fact]
    public async Task Burst_emits_distinct_observations_at_once()
    {
        var reports = await RunAsync("burst", 1, 5);

        Assert.Equal(5, reports.Select(r => r.ObservationId).Distinct().Count());
    }

    [Fact]
    public async Task Field_anomalies_change_only_their_field()
    {
        Assert.False(Reading((await RunAsync("suppress-field", 1, 1))[0]).TryGetProperty("y", out _));
        Assert.Equal(JsonValueKind.Null, Reading((await RunAsync("null", 1, 1))[0]).GetProperty("x").ValueKind);
        Assert.Equal(500, (await RunAsync("out-of-range", 1, 1))[0].Data.GetProperty("sampleLevel").GetInt32());
        Assert.Equal(JsonValueKind.String, (await RunAsync("malformed", 1, 1))[0].Data.GetProperty("sampleLevel").ValueKind);
        Assert.Null((await RunAsync("no-source-time", 1, 1))[0].SourceTimestamp);
    }

    [Fact]
    public async Task Duplicate_repeats_the_observation_id()
    {
        var reports = await RunAsync("duplicate", 1, 2);

        Assert.Equal(reports[0].ObservationId, reports[1].ObservationId);
        Assert.Equal(reports[0].SourceSessionId, reports[1].SourceSessionId);
    }

    [Fact]
    public async Task Late_delivers_an_older_observation_after_newer_ones()
    {
        var reports = await RunAsync("late", 3, 3);

        Assert.Equal([2, 3, 1], reports.Select(r => (r.SourceTimestamp!.Value - Harness.Epoch).TotalSeconds));
    }

    [Fact]
    public async Task A_scripted_run_has_exact_counts_in_statistics_and_diagnostics()
    {
        await using var harness = await SimulationHarness.StartedAsync(paused: true);
        long processed = 0;
        async Task ScriptAsync(string scenario, int steps, long attempted)
        {
            await harness.ScenarioAsync(scenario);
            await harness.StepAsync(steps);
            processed += attempted;
            await harness.ProcessedAsync(processed);
        }

        await ScriptAsync("normal", 3, 3); // 3 emitted
        await ScriptAsync("silent", 2, 2); // 2 suppressed
        await ScriptAsync("interrupted", 1, 1); // 1 suppressed
        await ScriptAsync("duplicate", 2, 4); // 4 emitted, 2 of them duplicates
        await ScriptAsync("burst", 1, 5); // 5 emitted
        await ScriptAsync("malformed", 2, 2); // 2 emitted and malformed
        await ScriptAsync("late", 3, 3); // 1 delayed, then all 3 emitted
        await harness.TakeAsync(17);

        var expected = new SyntheticCounts("demo.uav-a", 20, 3, 17, 2, 1, 2);
        Assert.Equal(expected, harness.Counts);
        var output = await harness.ControlAsync("statistics");
        Assert.Equal(
            """{"attempted":20,"suppressed":3,"emitted":17,"duplicate":2,"delayed":1,"malformed":2}""",
            output.GetRawText());

        await harness.ControlAsync("reset");
        Assert.Equal(expected, harness.Counts);
    }

    [Fact]
    public async Task The_fixture_dataset_reports_no_synthetic_counters()
    {
        await using var harness = await Harness.StartedAsync();

        await harness.RunPeriodsAsync(2);

        Assert.Empty(harness.Provider.GetCounts());
    }

    private static async Task<List<IncomingReport>> RunAsync(string scenario, int steps, int reports)
    {
        await using var harness = await SimulationHarness.StartedAsync(paused: true);
        await harness.ScenarioAsync(scenario);
        await harness.StepAsync(steps);
        return await harness.TakeAsync(reports);
    }

    private static JsonElement Reading(IncomingReport report) => report.Data.GetProperty("readings");
}
