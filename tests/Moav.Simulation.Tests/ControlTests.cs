using Microsoft.Extensions.Time.Testing;
using Moav.Simulation.Anomalies;
using Moav.Simulation.Control;
using Moav.Simulation.Generators;
using Moav.Simulation.Scheduling;

namespace Moav.Simulation.Tests;

public sealed class ControlTests
{
    private readonly SimulationScheduler scheduler;
    private readonly AnomalyPipeline pipeline = new(7);
    private readonly DatasetGenerator generator = new(Datasets.Load(), 7, Datasets.Start);
    private readonly SimulationController controller;

    public ControlTests()
    {
        scheduler = new SimulationScheduler(new FakeTimeProvider(), generator.Periods);
        controller = new SimulationController(
            scheduler, pipeline, Datasets.Load().Scenarios, "normal", generation => $"session-{generation}");
    }

    private async Task<List<string>> StepAsync(int count)
    {
        var output = new List<string>();
        Assert.Equal(ControlStatus.Applied, controller.Step(count).Status);
        for (var i = 0; i < count; i++)
        {
            var scheduled = await scheduler.NextAsync(TestContext.Current.CancellationToken);
            output.AddRange(pipeline.Process(generator.Sample(scheduled)!.ToAnomalyItem())
                .Select(e => $"{e.Item.ObservationId} {e.Item.SourceTimestamp:O} {e.Item.Data.GetRawText()}"));
        }

        return output;
    }

    [Fact]
    public async Task Paused_steps_are_accepted_in_full_or_rejected_until_capacity_returns()
    {
        controller.Pause();
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(ControlStatus.Applied, controller.Step(100).Status);
        }

        Assert.Equal(ControlStatus.StepCapacityExceeded, controller.Step(100).Status);
        await scheduler.NextAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ControlStatus.StepCapacityExceeded, controller.Step(2).Status);
        Assert.Equal(ControlStatus.Applied, controller.Step().Status);
        for (var i = 0; i < 10_000; i++)
        {
            Assert.True(scheduler.NextAsync(TestContext.Current.CancellationToken).IsCompletedSuccessfully);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var waiting = scheduler.NextAsync(stop.Token);
        Assert.False(waiting.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
    }

    [Fact]
    public void Pause_resume_and_speed_change_the_state_and_step_needs_a_pause()
    {
        Assert.Equal(new SimulationState("session-1", 1, false, 1, "normal"), controller.State);
        Assert.Equal(ControlStatus.NotPaused, controller.Step().Status);

        Assert.True(controller.Pause().State.Paused);
        Assert.True(controller.Pause().State.Paused);
        Assert.Equal(ControlStatus.Applied, controller.Step().Status);
        Assert.Equal(ControlStatus.InvalidArgument, controller.Step(0).Status);
        Assert.Equal(ControlStatus.InvalidArgument, controller.Step(101).Status);
        Assert.Equal(10, controller.SetSpeed(10).State.Speed);
        Assert.Equal(ControlStatus.InvalidArgument, controller.SetSpeed(101).Status);
        Assert.Equal("mixed", controller.SelectScenario("mixed").State.Scenario);
        Assert.Equal(ControlStatus.UnknownScenario, controller.SelectScenario("absent").Status);
        Assert.Equal(new SimulationState("session-1", 1, true, 10, "mixed"), controller.State);
        Assert.False(controller.Resume().State.Paused);
    }

    [Fact]
    public async Task Reset_opens_the_next_session_replays_the_seed_and_keeps_statistics()
    {
        controller.Pause();
        controller.SelectScenario("mixed");
        var first = await StepAsync(20);
        var before = controller.Statistics;

        var reset = controller.Reset();

        Assert.Equal(new SimulationState("session-2", 2, true, 1, "mixed"), reset.State);
        Assert.Equal(1, controller.GenerationOf("session-1"));
        Assert.Equal(2, controller.GenerationOf("session-2"));
        Assert.Null(controller.GenerationOf("session-3"));
        Assert.Equal(before.Anomalies.Attempted, controller.Statistics.Anomalies.Attempted);
        Assert.Equal(before.Anomalies.Emitted, controller.Statistics.Anomalies.Emitted);
        Assert.Equal(1, controller.Statistics.Resets);

        Assert.Equal(first, await StepAsync(20));
        Assert.Equal(before.Anomalies.Emitted * 2, controller.Statistics.Anomalies.Emitted);
    }

    [Fact]
    public async Task An_occurrence_of_the_previous_session_is_counted_and_not_emitted()
    {
        controller.Pause();
        controller.Step();
        var stale = generator.Sample(await scheduler.NextAsync(TestContext.Current.CancellationToken))!;

        controller.Reset();

        Assert.Empty(pipeline.Process(stale.ToAnomalyItem()));
        Assert.Equal((1, 1), (controller.Statistics.Anomalies.Attempted, controller.Statistics.Anomalies.Suppressed));
    }

    [Fact]
    public void Public_types_live_in_the_four_namespaces()
    {
        string[] namespaces =
        [
            "Moav.Simulation.Anomalies", "Moav.Simulation.Control", "Moav.Simulation.Generators", "Moav.Simulation.Scheduling",
        ];

        var used = typeof(SimulationController).Assembly.GetExportedTypes().Select(t => t.Namespace!).Distinct().Order();

        Assert.Equal(namespaces, used);
    }
}
