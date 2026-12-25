using Moav.Provider.Abstractions;

namespace Moav.Provider.GroundStation.Tests;

/// <summary>Scenario health events, the bounded health backlog and the replay record.</summary>
public sealed class RecordTests
{
    [Fact]
    public async Task Health_observer_sees_active_and_paused_scenario_changes()
    {
        await using var h = await Harness.StartedAsync();
        var reasons = new List<string?>();
        h.Provider.HealthChanged += (_, snapshot) => reasons.Add(snapshot.Sources[0].ReasonCode);

        await h.ControlAsync("station.sim.scenario", new { scenario = "duplicate" });
        await h.ControlAsync("station.sim.scenario", new { scenario = "malformed" });
        await h.ControlAsync("station.sim.pause");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await h.ControlAsync("station.sim.scenario", new { scenario = "normal" });

        Assert.Equal(["active-duplicate", "active-malformed", "paused-malformed", "paused-normal"], reasons);
        Assert.Equal(h.Clock.GetUtcNow(), h.Health.ChangedAt);
    }

    [Fact]
    public async Task Blocked_health_subscriber_receives_only_the_latest_pending_state()
    {
        await using var h = await Harness.StartedAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var received = new List<ProviderHealthSnapshot>();
        h.Provider.HealthChanged += (_, snapshot) =>
        {
            received.Add(snapshot);
            entered.TrySetResult();
            release.Wait(Harness.Guard, Harness.Token);
        };
        var first = Task.Run(() => h.RunAsync("station.sim.pause"), Harness.Token);
        await entered.Task.WaitAsync(Harness.Guard, Harness.Token);
        try
        {
            for (var i = 0; i < 100; i++)
            {
                await h.RunAsync("station.sim.resume");
                await h.RunAsync("station.sim.pause");
            }
        }
        finally
        {
            release.Set();
        }

        await first;
        Assert.Equal(199, h.Provider.SkippedHealthTransitions);
        Assert.Equal(2, received.Count);
        Assert.Same(h.Provider.Current, received[^1]);
    }

    [Fact]
    public async Task Reconstruct_a_run_from_its_recorded_inputs()
    {
        await using var h = await Harness.StartedAsync();
        await h.ControlAsync("station.sim.pause");
        await h.ControlAsync("station.sim.step", new { count = 1 });
        var reports = new List<IncomingReport> { await h.NextAsync() };
        await h.ControlAsync("station.sim.scenario", new { scenario = "duplicate" });
        await h.ControlAsync("station.sim.step", new { count = 1 });
        reports.AddRange(await h.TakeAsync(2));
        await h.ControlAsync("station.sim.reset");

        var sessions = h.Provider.ReplaySessions;
        Assert.Equal(2, sessions.Count);
        var record = sessions[0];
        Assert.Equal(reports[0].SourceSessionId, record.Initial.SessionId);
        Assert.Equal("station-scenarios-r1", record.ScenarioRevision);
        Assert.Equal(Simulation.Scheduling.SimulationEngine.Version, record.EngineVersion);
        Assert.False(string.IsNullOrEmpty(record.DatasetRevision));
        Assert.Equal((Harness.Epoch, h.Provider.Period), (record.Start, record.Period));
        Assert.Equal(["pause", "step", "scenario", "step", "reset"], record.Inputs.Select(i => i.Command));
        Assert.Equal([0, 0, 1, 1, 2], record.Inputs.Select(i => i.AfterEvents));

        await using var replay = await Harness.StartedAsync();
        var replayed = new List<IncomingReport>();
        var copies = 1;
        foreach (var input in record.Inputs)
        {
            await replay.ControlAsync("station.sim." + input.Command, input.Arguments);
            if (input.Command == "scenario")
            {
                copies = input.Arguments.GetProperty("scenario").GetString() == "duplicate" ? 2 : 1;
            }
            else if (input.Command == "step")
            {
                replayed.AddRange(await replay.TakeAsync(copies * input.Arguments.GetProperty("count").GetInt32()));
            }
        }

        Assert.Equal(reports.Select(Harness.Describe), replayed.Select(Harness.Describe));
    }
}
