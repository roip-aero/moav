using Moav.Application.Catalog;
using Moav.Provider.Abstractions;
using Moav.Provider.Testing;

namespace Moav.Provider.GroundStation.Tests;

public sealed class GenerationTests
{
    [Fact]
    public async Task Provider_passes_conformance()
    {
        await using var probe = new GroundStationProvider();
        var catalog = CatalogCompiler.Compile(await probe.LoadCatalogAsync(Harness.Token), "test.adapter");

        var result = await ProviderConformance.CheckAsync(
            () =>
            {
                var clock = new Harness();
                var provider = clock.Provider;
                return new ProviderUnderTest(provider, provider, provider, provider)
                {
                    Advance = _ =>
                    {
                        clock.Clock.Advance(provider.Period);
                        return Task.CompletedTask;
                    },
                };
            },
            new ProviderConformanceOptions
            {
                SchemaValidator = (_, data) =>
                    catalog.TryGetReport("demo.station", "station.activity", out var plan) ? plan.Schema.Validate(data) : "?",
            },
            Harness.Token);

        result.EnsurePassed();
    }

    [Fact]
    public async Task Reports_are_attributed_and_timed_on_the_injected_clock()
    {
        await using var harness = await Harness.StartedAsync();

        var reports = await harness.RunPeriodsAsync(3);

        Assert.All(reports, r =>
        {
            Assert.Equal(("demo.station", "desk-1", "station.activity"), (r.ProviderId, r.EntityId, r.ReportId));
            Assert.NotNull(r.SourceSessionId);
        });
        Assert.Equal(["station-1", "station-2", "station-3"], reports.Select(r => r.ObservationId));
        Assert.Equal(
            [Harness.Epoch.AddSeconds(1), Harness.Epoch.AddSeconds(2), Harness.Epoch.AddSeconds(3)],
            reports.Select(r => r.SourceTimestamp!.Value));
    }

    [Fact]
    public async Task Equal_inputs_repeat_the_same_scripted_activity()
    {
        await using var first = await Harness.StartedAsync();
        await using var second = await Harness.StartedAsync();

        var a = await first.RunPeriodsAsync(20);
        var b = await second.RunPeriodsAsync(20);

        Assert.Equal(a.Select(Harness.Describe), b.Select(Harness.Describe));
        Assert.True(a.Select(r => r.Data.GetRawText()).Distinct().Count() > 1);
        Assert.NotEqual(a[0].SourceSessionId, b[0].SourceSessionId);
    }

    [Fact]
    public async Task Reset_opens_a_new_generation_and_keeps_statistics()
    {
        await using var harness = await Harness.StartedAsync();
        var before = await harness.RunPeriodsAsync(2);
        await harness.ControlAsync("station.sim.reset");
        var after = await harness.RunPeriodsAsync(2);

        Assert.Equal(before.Select(r => r.Data.GetRawText()), after.Select(r => r.Data.GetRawText()));
        Assert.Equal(1, harness.Provider.ConfirmedGeneration("demo.station", before[0].SourceSessionId!));
        Assert.Equal(2, harness.Provider.ConfirmedGeneration("demo.station", after[0].SourceSessionId!));
        Assert.Null(harness.Provider.ConfirmedGeneration("demo.uav-a", after[0].SourceSessionId!));
        var statistics = await harness.ControlAsync("station.sim.statistics");
        Assert.Equal(4, statistics.GetProperty("emitted").GetInt64());
        Assert.Equal(1, statistics.GetProperty("resets").GetInt64());
    }

    [Fact]
    public async Task A_slow_reader_holds_production_back_without_losing_reports()
    {
        await using var harness = await Harness.StartedAsync(bufferCapacity: 1);
        harness.Clock.Advance(harness.Provider.Period * 5);

        var reports = await harness.TakeAsync(5);

        Assert.Equal(
            Enumerable.Range(1, 5).Select(i => $"station-{i}"), reports.Select(r => r.ObservationId));
        Assert.Equal(new SyntheticCounts("demo.station", 5, 0, 5, 0, 0, 0), harness.Counts);
    }
}
