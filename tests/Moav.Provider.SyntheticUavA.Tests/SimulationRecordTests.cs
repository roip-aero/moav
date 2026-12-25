using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA.Tests;

/// <summary>Scenario health events, the bounded health backlog and the replay record of simulation mode.</summary>
public sealed class SimulationRecordTests
{
    [Fact]
    public async Task Health_observer_sees_active_and_paused_scenario_changes()
    {
        await using var h = await SimulationHarness.StartedAsync();
        var reasons = new List<string?>();
        h.Provider.HealthChanged += (_, snapshot) => reasons.Add(snapshot.Sources[0].ReasonCode);

        await h.ScenarioAsync("duplicate");
        await h.ScenarioAsync("malformed");
        await h.ControlAsync("pause");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await h.ScenarioAsync("normal");

        Assert.Equal(["producing-duplicate", "producing-malformed", "paused-malformed", "paused-normal"], reasons);
        Assert.Equal(h.Clock.GetUtcNow(), h.Health.ChangedAt);
    }

    [Fact]
    public async Task Blocked_health_subscriber_has_a_bounded_backlog_ending_in_the_latest_state()
    {
        await using var h = await SimulationHarness.StartedAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var received = new List<ProviderHealthSnapshot>();
        h.Provider.HealthChanged += (_, snapshot) =>
        {
            received.Add(snapshot);
            entered.TrySetResult();
            release.Wait(Harness.Guard, Harness.Token);
        };
        var first = Task.Run(() => h.ControlAsync("pause"), Harness.Token);
        await entered.Task.WaitAsync(Harness.Guard, Harness.Token);
        try
        {
            for (var i = 0; i < 100; i++)
            {
                await h.ControlAsync("resume");
                await h.ControlAsync("pause");
            }
        }
        finally
        {
            release.Set();
        }

        await first;

        // The one being delivered plus a backlog of eight; the other 192 are counted.
        Assert.Equal(9, received.Count);
        Assert.Equal(192, h.Provider.SkippedHealthTransitions);
        Assert.Same(h.Provider.Current, received[^1]);
    }

    [Fact]
    public async Task Reconstruct_a_run_from_its_recorded_inputs()
    {
        await using var h = await SimulationHarness.StartedAsync(seed: 73, paused: true, interval: 321);
        await h.StepAsync();
        var reports = new List<IncomingReport> { await h.NextAsync() };
        await h.ControlAsync("speed", """{"speed":2}""");
        await h.ScenarioAsync("duplicate");
        await h.StepAsync();
        reports.AddRange(await h.TakeAsync(2));
        await h.ControlAsync("reset");

        var sessions = h.Provider.ReplaySessions;
        Assert.Equal(2, sessions.Count);
        var record = sessions[0];
        Assert.Equal(reports[0].SourceSessionId, record.Initial.SessionId);
        Assert.Equal(("demo.uav-a", "a-scenarios-r1", 73), (record.ProviderId, record.ScenarioRevision, record.Seed));
        Assert.Equal(Simulation.Scheduling.SimulationEngine.Version, record.EngineVersion);
        Assert.False(string.IsNullOrEmpty(record.DatasetRevision));
        Assert.Equal((Harness.Epoch, h.Provider.Period), (record.Start, record.Period));
        Assert.Equal(["pause", "step", "speed", "scenario", "step", "reset"], record.Inputs.Select(i => i.Command));
        Assert.Equal([0, 0, 1, 1, 1, 2], record.Inputs.Select(i => i.AfterEvents));
        Assert.Equal("duplicate", sessions[1].Initial.Scenario);

        // The recorded arguments are valid inputs of the operations they name.
        await using var replay = await SimulationHarness.StartedAsync(
            seed: record.Seed, interval: (int)record.Period.TotalMilliseconds);
        var replayed = new List<IncomingReport>();
        var copies = 1;
        foreach (var input in record.Inputs)
        {
            await replay.ControlAsync(input.Command, input.Arguments.GetRawText());
            if (input.Command == "scenario")
            {
                copies = input.Arguments.GetProperty("scenario").GetString() == "duplicate" ? 2 : 1;
            }
            else if (input.Command == "step")
            {
                replayed.AddRange(await replay.TakeAsync(copies * input.Arguments.GetProperty("count").GetInt32()));
            }
        }

        Assert.Equal(reports.Select(Describe), replayed.Select(Describe));

        static string Describe(IncomingReport report) =>
            $"{report.EntityId}|{report.ObservationId}|{report.SourceTimestamp:O}|{report.Data.GetRawText()}";
    }
}
