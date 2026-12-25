using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Moav.Application.Catalog;
using Moav.Provider.Abstractions;
using Moav.Provider.Testing;

namespace Moav.Provider.SyntheticUavB.Tests;

public sealed class GenerationTests
{
    [Fact]
    public async Task Provider_passes_conformance()
    {
        static ProviderUnderTest Create()
        {
            var clock = new FakeTimeProvider(Harness.Epoch);
            var provider = new SyntheticUavBProvider(new SyntheticUavBOptions { Seed = 3 }, clock);
            return new ProviderUnderTest(provider, provider, provider, provider)
            {
                Advance = _ =>
                {
                    clock.Advance(provider.Period);
                    return Task.CompletedTask;
                },
            };
        }

        await using var sample = new SyntheticUavBProvider();
        var catalog = await sample.LoadCatalogAsync(Harness.Token);
        var compiled = CatalogCompiler.Compile(catalog, "test.adapter");
        Assert.True(compiled.TryGetReport("demo.uav-b", "b.inspection", out var plan));
        var options = new ProviderConformanceOptions { SchemaValidator = (_, data) => plan.Schema.Validate(data) };

        var result = await ProviderConformance.CheckAsync(Create, options, Harness.Token);

        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task Equal_seeds_repeat_the_logical_events_and_other_seeds_differ()
    {
        await using var first = await Harness.StartedAsync(seed: 11);
        await using var second = await Harness.StartedAsync(seed: 11);
        await using var other = await Harness.StartedAsync(seed: 12);

        var a = (await first.RunPeriodsAsync(20)).Select(Harness.Describe).ToArray();
        var b = (await second.RunPeriodsAsync(20)).Select(Harness.Describe).ToArray();
        var c = (await other.RunPeriodsAsync(20)).Select(Harness.Describe).ToArray();

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public async Task Reports_carry_an_explicit_null_a_nested_object_and_arrays()
    {
        await using var harness = await Harness.StartedAsync();

        var reports = await harness.RunPeriodsAsync(4);

        Assert.All(reports, report =>
        {
            Assert.Equal("demo.uav-b", report.ProviderId);
            Assert.Equal("unit-b", report.EntityId);
            Assert.Equal(JsonValueKind.Object, report.Data.GetProperty("summary").ValueKind);
            Assert.Equal(JsonValueKind.Array, report.Data.GetProperty("labels").ValueKind);
            Assert.Equal(JsonValueKind.Array, report.Data.GetProperty("samples").ValueKind);
        });
        Assert.Contains(reports, r => r.Data.GetProperty("summary").GetProperty("note").ValueKind == JsonValueKind.Null);
        Assert.Contains(reports, r => r.Data.GetProperty("summary").GetProperty("note").ValueKind == JsonValueKind.String);
        Assert.Equal(
            Enumerable.Range(1, 4).Select(i => (DateTimeOffset?)Harness.Epoch.AddSeconds(i)),
            reports.Select(r => r.SourceTimestamp));
    }

    [Fact]
    public async Task Reset_raises_the_generation_by_one_and_repeats_the_events()
    {
        await using var harness = await Harness.StartedAsync();
        var before = await harness.RunPeriodsAsync(3);
        var firstSession = before[0].SourceSessionId!;

        var state = await harness.ControlAsync("b.sim.reset");
        var after = await harness.RunPeriodsAsync(3);

        var secondSession = after[0].SourceSessionId!;
        Assert.NotEqual(firstSession, secondSession);
        Assert.Equal(1, harness.Provider.ConfirmedGeneration("demo.uav-b", firstSession));
        Assert.Equal(2, harness.Provider.ConfirmedGeneration("demo.uav-b", secondSession));
        Assert.Equal(2, state.GetProperty("generation").GetInt64());
        Assert.Null(harness.Provider.ConfirmedGeneration("demo.uav-a", secondSession));
        Assert.Null(harness.Provider.ConfirmedGeneration("demo.uav-b", "unknown"));
        Assert.Equal(before.Select(r => r.ObservationId), after.Select(r => r.ObservationId));
        Assert.Equal(before.Select(r => r.Data.GetRawText()), after.Select(r => r.Data.GetRawText()));
    }

    [Fact]
    public async Task Restart_opens_a_later_generation_in_the_normal_state_and_keeps_counts()
    {
        await using var harness = await Harness.StartedAsync();
        var first = (await harness.RunPeriodsAsync(2))[0].SourceSessionId!;
        await harness.ControlAsync("b.sim.scenario", new { scenario = "silent" });
        await harness.ControlAsync("b.sim.pause");
        await harness.Provider.StopAsync(Harness.Token);
        Assert.False(await harness.MoveNext().WaitAsync(Harness.Guard, Harness.Token));

        await using var restarted = harness.Provider.ReadAsync(Harness.Token).GetAsyncEnumerator(Harness.Token);
        await harness.Provider.StartAsync(Harness.Token);
        var read = restarted.MoveNextAsync();
        harness.Clock.Advance(harness.Provider.Period);

        Assert.True(await read.AsTask().WaitAsync(Harness.Guard, Harness.Token));
        Assert.Equal(1, harness.Provider.ConfirmedGeneration("demo.uav-b", first));
        Assert.Equal(2, harness.Provider.ConfirmedGeneration("demo.uav-b", restarted.Current.SourceSessionId!));
        Assert.Equal(SourceActivity.Active, harness.Health.Activity);
        Assert.Equal(3, harness.Counts.Emitted);
        await harness.Provider.ReleaseAsync(Harness.Token);
    }

    [Fact]
    public async Task A_slow_reader_slows_production_without_dropping_reports()
    {
        await using var harness = await Harness.StartedAsync(bufferCapacity: 1);
        await using var unhurried = await Harness.StartedAsync(bufferCapacity: 64);

        harness.Clock.Advance(harness.Provider.Period * 30);
        var slow = await harness.TakeAsync(30);
        var expected = await unhurried.RunPeriodsAsync(30);

        Assert.Equal(expected.Select(Harness.Describe), slow.Select(Harness.Describe));
        Assert.Equal(0, harness.Counts.Suppressed);
    }
}
