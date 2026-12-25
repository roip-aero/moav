using System.Text.Json;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavB.Tests;

public sealed class AnomalyTests
{
    private static JsonElement Summary(IncomingReport report) => report.Data.GetProperty("summary");

    [Fact]
    public async Task Scripted_anomaly_run_produces_exact_reports_and_counts()
    {
        await using var harness = await Harness.StartedAsync(bufferCapacity: 64);
        await harness.ControlAsync("b.sim.pause");

        await harness.StepScenarioAsync("normal", 2, 2);
        var normal = await harness.TakeAsync(2);
        await harness.StepScenarioAsync("silent", 3, 5);
        await harness.StepScenarioAsync("burst", 1, 10);
        var burst = await harness.TakeAsync(5);
        await harness.StepScenarioAsync("duplicate", 2, 14);
        var duplicate = await harness.TakeAsync(4);
        await harness.StepScenarioAsync("malformed", 2, 16);
        var malformed = await harness.TakeAsync(2);
        await harness.StepScenarioAsync("suppress-field", 1, 17);
        var suppressedField = await harness.NextAsync();
        await harness.StepScenarioAsync("null", 1, 18);
        var nulled = await harness.NextAsync();
        await harness.StepScenarioAsync("out-of-range", 1, 19);
        var outOfRange = await harness.NextAsync();
        await harness.StepScenarioAsync("no-source-time", 1, 20);
        var untimed = await harness.NextAsync();
        await harness.StepScenarioAsync("interrupted", 2, 22);
        await harness.StepScenarioAsync("late", 4, 26);
        var late = await harness.TakeAsync(3);
        await harness.StepScenarioAsync("normal", 1, 27);
        var released = await harness.TakeAsync(2);

        Assert.Equal(["b-1", "b-2"], normal.Select(r => r.ObservationId));
        Assert.Equal(["b-6", "b-6~1", "b-6~2", "b-6~3", "b-6~4"], burst.Select(r => r.ObservationId));
        Assert.Equal(["b-7", "b-7", "b-8", "b-8"], duplicate.Select(r => r.ObservationId));
        Assert.All(malformed, r => Assert.Equal(JsonValueKind.String, Summary(r).GetProperty("score").ValueKind));
        Assert.False(Summary(suppressedField).TryGetProperty("note", out _));
        Assert.Equal(JsonValueKind.Null, Summary(nulled).GetProperty("score").ValueKind);
        Assert.Equal(9999, Summary(outOfRange).GetProperty("score").GetInt32());
        Assert.Null(untimed.SourceTimestamp);
        // Events 17 and 20 are held; 17 follows 18, and 20 is released by the return to normal.
        Assert.Equal(["b-18", "b-17", "b-19"], late.Select(r => r.ObservationId));
        Assert.Equal(["b-21", "b-20"], released.Select(r => r.ObservationId));
        Assert.Equal(new SyntheticCounts("demo.uav-b", 27, 5, 22, 2, 2, 2), harness.Counts);

        var statistics = await harness.ControlAsync("b.sim.statistics");
        Assert.Equal(27, statistics.GetProperty("attempted").GetInt64());
        Assert.Equal(5, statistics.GetProperty("suppressed").GetInt64());
        Assert.Equal(22, statistics.GetProperty("emitted").GetInt64());
        Assert.Equal(2, statistics.GetProperty("duplicate").GetInt64());
        Assert.Equal(2, statistics.GetProperty("delayed").GetInt64());
        Assert.Equal(2, statistics.GetProperty("malformed").GetInt64());
    }

    [Fact]
    public async Task Held_reports_are_counted_as_suppressed_on_reset_and_stop()
    {
        await using var harness = await Harness.StartedAsync();
        await harness.ControlAsync("b.sim.pause");
        await harness.StepScenarioAsync("late", 1, 1);

        await harness.ControlAsync("b.sim.reset");
        Assert.Equal(new SyntheticCounts("demo.uav-b", 1, 1, 0, 0, 1, 0), harness.Counts);

        await harness.ControlAsync("b.sim.step", new { count = 1 });
        await Harness.EventuallyAsync(() => harness.Counts.Attempted == 2);
        await harness.Provider.StopAsync(Harness.Token);

        Assert.Equal(new SyntheticCounts("demo.uav-b", 2, 2, 0, 0, 2, 0), harness.Counts);
    }
}
