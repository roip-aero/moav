using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Provider.Abstractions;
using Moav.Provider.Testing;

namespace Moav.Provider.Benchmark.Tests;

public sealed class RateTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task Provider_passes_conformance()
    {
        await using var probe = new BenchmarkProvider();
        var catalog = CatalogCompiler.Compile(await probe.LoadCatalogAsync(Harness.Token), "test.adapter");

        var result = await ProviderConformance.CheckAsync(
            () =>
            {
                var harness = new Harness();
                var provider = harness.Provider;
                return new ProviderUnderTest(provider, provider, provider, provider)
                {
                    Advance = _ =>
                    {
                        harness.Clock.Advance(Second);
                        return Task.CompletedTask;
                    },
                    ReportsPerTick = 300,
                };
            },
            new ProviderConformanceOptions
            {
                Ticks = 2,
                SchemaValidator = (schema, data) =>
                    catalog.TryGetReport(
                        "demo.benchmark", schema.SchemaId == "bench.fast" ? "bench.fast-00" : "bench.slow-00", out var plan)
                        ? plan.Schema.Validate(data)
                        : "?",
            },
            Harness.Token);

        result.EnsurePassed();
    }

    [Fact]
    public async Task One_second_yields_300_reports_and_7500_present_values()
    {
        await using var harness = await Harness.StartedAsync();

        harness.Clock.Advance(Second);
        var reports = await harness.TakeAsync(300);

        Assert.False(harness.MoveNext().IsCompleted);
        Assert.Equal(7500, reports.Sum(r => r.Data.EnumerateObject().Count()));
        Assert.Equal(new BenchmarkStatistics(300, 300, 0, 7500, 2500), harness.Statistics);
        var rates = reports.GroupBy(r => r.ReportId).GroupBy(g => (g.Key[..10], g.Count())).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(new() { [("bench.fast", 5)] = 50, [("bench.slow", 1)] = 50 }, rates);
        Assert.Equal(300, reports.Select(r => r.ObservationId).Distinct().Count());
        Assert.All(reports, r => Assert.InRange(r.SourceTimestamp!.Value, Harness.Epoch, Harness.Epoch + Second));
    }

    [Fact]
    public async Task Production_follows_the_clock_in_small_steps()
    {
        await using var harness = await Harness.StartedAsync();
        var total = 0;

        for (var step = 0; step < 10; step++)
        {
            harness.Clock.Advance(Second / 10);
            total += (await harness.TakeAsync(30)).Count;
            Assert.False(harness.MoveNext().IsCompleted);
        }

        Assert.Equal(300, total);
    }

    [Fact]
    public async Task Slow_reports_cycle_through_their_optional_fields()
    {
        await using var harness = await Harness.StartedAsync();

        harness.Clock.Advance(Second * 3);
        var slow = (await harness.TakeAsync(900)).Where(r => r.ReportId == "bench.slow-07").ToList();

        Assert.Equal(3, slow.Count);
        var fields = slow.Select(r => r.Data.EnumerateObject().Select(p => p.Name).ToArray()).ToList();
        Assert.All(fields, names => Assert.Equal(25, names.Length));
        Assert.Equal(75, fields.SelectMany(f => f).Distinct().Count());
    }

    [Fact]
    public async Task Peak_profile_runs_ten_seconds_then_returns_to_sustained()
    {
        await using var harness = await Harness.StartedAsync(
            new BenchmarkOptions { Profile = BenchmarkProfile.Peak, BufferCapacity = 20_000 });

        for (var second = 0; second < 10; second++)
        {
            harness.Clock.Advance(Second);
            var peak = await harness.TakeAsync(1500);
            Assert.Equal(37_500, peak.Sum(r => r.Data.EnumerateObject().Count()));
            Assert.False(harness.MoveNext().IsCompleted);
        }

        harness.Clock.Advance(Second);
        await harness.TakeAsync(300);

        Assert.False(harness.MoveNext().IsCompleted);
        Assert.Equal(15_300, harness.Statistics.Offered);
    }

    [Fact]
    public async Task A_slow_reader_cannot_pass_as_the_full_rate()
    {
        await using var harness = await Harness.StartedAsync(new BenchmarkOptions { BufferCapacity = 10 });

        harness.Clock.Advance(Second);
        await Harness.EventuallyAsync(() => harness.Statistics.Delayed == 300 - 10);

        Assert.Equal((300L, 0L), (harness.Statistics.Offered, harness.Statistics.Emitted));
        Assert.Equal(new SyntheticCounts("demo.benchmark", 300, 0, 0, 0, 290, 0), Assert.Single(harness.Provider.GetCounts()));

        var reports = await harness.TakeAsync(300);

        Assert.Equal(300, reports.Count);
        Assert.Equal(new BenchmarkStatistics(300, 300, 290, 7500, 2500), harness.Statistics);
    }

    [Fact]
    public async Task Stopping_keeps_the_offered_backlog_visible()
    {
        await using var harness = await Harness.StartedAsync(new BenchmarkOptions { BufferCapacity = 10 });
        harness.Clock.Advance(Second);
        await Harness.EventuallyAsync(() => harness.Statistics.Delayed == 290);

        await harness.Provider.StopAsync(Harness.Token);
        harness.Clock.Advance(Second * 10);

        Assert.Equal((300L, 0L, 290L), (harness.Statistics.Offered, harness.Statistics.Emitted, harness.Statistics.Delayed));
    }

    [Fact]
    public async Task A_restart_opens_a_new_session_and_counts_cumulatively()
    {
        await using var harness = await Harness.StartedAsync();
        harness.Clock.Advance(Second);
        var first = await harness.TakeAsync(300);
        await harness.Provider.StopAsync(Harness.Token);
        Assert.False(await harness.MoveNext().WaitAsync(Harness.Guard, Harness.Token));

        await harness.Provider.StartAsync(Harness.Token);
        harness.Clock.Advance(Second);
        var reader = harness.Provider.ReadAsync(Harness.Token).GetAsyncEnumerator(Harness.Token);
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(Harness.Guard, Harness.Token));
        var next = reader.Current;
        await reader.DisposeAsync();

        Assert.Equal(1, harness.Provider.ConfirmedGeneration("demo.benchmark", first[0].SourceSessionId!));
        Assert.Equal(2, harness.Provider.ConfirmedGeneration("demo.benchmark", next.SourceSessionId!));
        Assert.Equal(600, harness.Statistics.Offered);
        Assert.Equal(301, harness.Statistics.Emitted);
    }

    [Fact]
    public async Task Equal_definitions_repeat_reports()
    {
        await using var first = await Harness.StartedAsync();
        await using var second = await Harness.StartedAsync();
        first.Clock.Advance(Second);
        second.Clock.Advance(Second);

        static string Describe(IncomingReport r) =>
            $"{r.ReportId}|{r.ObservationId}|{r.SourceTimestamp:O}|{JsonSerializer.Serialize(r.Data)}";
        Assert.Equal(
            (await first.TakeAsync(300)).Select(Describe),
            (await second.TakeAsync(300)).Select(Describe));
    }
}
