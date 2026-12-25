using System.Text.Json;
using Moav.Contracts.Errors;
using Moav.Provider.Abstractions;
using CorvusSchema = Corvus.Json.Validator.JsonSchema;

namespace Moav.Provider.SyntheticUavA.Tests;

public sealed class SimulationControlTests
{
    [Fact]
    public async Task Health_follows_pause_silence_interruption_and_recovery()
    {
        await using var harness = await SimulationHarness.StartedAsync();
        var changes = new List<(SourceConnectivity, SourceActivity)>();
        harness.Provider.HealthChanged += (_, s) => changes.Add((s.Sources[0].Connectivity, s.Sources[0].Activity));

        await harness.ControlAsync("pause");
        await harness.ControlAsync("resume");
        await harness.ScenarioAsync("silent");
        await harness.ScenarioAsync("interrupted");
        await harness.ScenarioAsync("normal");

        Assert.Equal(
            [
                (SourceConnectivity.Connected, SourceActivity.Paused),
                (SourceConnectivity.Connected, SourceActivity.Active),
                (SourceConnectivity.Connected, SourceActivity.Silent),
                (SourceConnectivity.Reconnecting, SourceActivity.Unavailable),
                (SourceConnectivity.Connected, SourceActivity.Active),
            ],
            changes);
    }

    [Fact]
    public async Task Interruption_produces_nothing_and_keeps_the_stream_open()
    {
        await using var harness = await SimulationHarness.StartedAsync();
        var read = harness.MoveNext();
        await harness.ScenarioAsync("interrupted");

        for (var i = 1; i <= 3; i++)
        {
            harness.Clock.Advance(harness.Provider.Period);
            await harness.ProcessedAsync(i);
        }

        Assert.False(read.IsCompleted);
        Assert.Equal((3, 3, 0), (harness.Counts.Attempted, harness.Counts.Suppressed, harness.Counts.Emitted));
        await harness.ScenarioAsync("normal");
        harness.Clock.Advance(harness.Provider.Period);
        Assert.Equal(Harness.Epoch.AddSeconds(4), (await harness.NextAsync()).SourceTimestamp);
    }

    [Fact]
    public async Task Controls_run_while_paused_or_interrupted()
    {
        await using var harness = await SimulationHarness.StartedAsync(paused: true);
        await harness.ScenarioAsync("interrupted");

        await harness.StepAsync(2);
        await harness.ProcessedAsync(2);
        var state = await harness.ControlAsync("speed", """{"speed":2}""");
        await harness.ControlAsync("statistics");
        await harness.ControlAsync("reset");

        Assert.True(state.GetProperty("paused").GetBoolean());
        Assert.Equal(2, state.GetProperty("speed").GetDouble());
        Assert.Equal("interrupted", state.GetProperty("scenario").GetString());
        Assert.Equal(SourceConnectivity.Reconnecting, harness.Health.Connectivity);
        await harness.ScenarioAsync("normal");
        Assert.Equal(SourceActivity.Paused, harness.Health.Activity);
    }

    [Fact]
    public async Task Speed_accelerates_the_logical_clock()
    {
        await using var harness = await SimulationHarness.StartedAsync();
        await harness.ControlAsync("speed", """{"speed":10}""");
        var read = harness.NextAsync();

        harness.Clock.Advance(TimeSpan.FromMilliseconds(100));

        Assert.Equal(Harness.Epoch.AddSeconds(1), (await read).SourceTimestamp);
    }

    [Theory]
    [InlineData("a.sim.step", """{"count":0}""")]
    [InlineData("a.sim.step", """{"count":101}""")]
    [InlineData("a.sim.speed", """{"speed":0.05}""")]
    [InlineData("a.sim.speed", """{"speed":101}""")]
    [InlineData("a.sim.speed", "{}")]
    [InlineData("a.sim.scenario", """{"scenario":"unknown"}""")]
    [InlineData("a.sim.sample", """{"count":21}""")]
    [InlineData("a.sim.pause", "null")]
    public async Task Invalid_input_is_a_bounded_failure(string operationId, string input)
    {
        await using var harness = await SimulationHarness.StartedAsync(paused: true);

        var result = await harness.ExecuteAsync(operationId, input);

        Assert.Equal(ErrorCodes.InputSchemaInvalid, result.Error!.Code);
    }

    [Fact]
    public async Task Step_while_running_fails_without_effect()
    {
        await using var harness = await SimulationHarness.StartedAsync();

        var result = await harness.ExecuteAsync("a.sim.step", """{"count":1}""");

        Assert.Equal(ErrorCodes.ProviderFailure, result.Error!.Code);
        Assert.Equal(0, harness.Counts.Attempted);
    }

    [Fact]
    public async Task Reset_opens_a_session_of_the_next_generation_and_keeps_earlier_ones()
    {
        await using var harness = await SimulationHarness.StartedAsync(paused: true);
        ISyntheticSessions sessions = harness.Provider;
        await harness.StepAsync(2);
        var before = await harness.TakeAsync(2);

        var state = await harness.ControlAsync("reset");
        await harness.StepAsync(2);
        var after = await harness.TakeAsync(2);

        var first = before[0].SourceSessionId!;
        var second = after[0].SourceSessionId!;
        Assert.NotEqual(first, second);
        Assert.Equal(second, harness.Provider.CurrentSessionId);
        Assert.Equal(1, sessions.ConfirmedGeneration("demo.uav-a", first));
        Assert.Equal(2, sessions.ConfirmedGeneration("demo.uav-a", second));
        Assert.Equal(2, state.GetProperty("generation").GetInt64());
        Assert.Null(sessions.ConfirmedGeneration("demo.uav-a", "unknown"));
        Assert.Null(sessions.ConfirmedGeneration("demo.other", second));
        Assert.Equal(before.Select(Harness.Describe), after.Select(Harness.Describe));
    }

    [Fact]
    public async Task A_restart_also_advances_the_generation()
    {
        await using var harness = await SimulationHarness.StartedAsync();
        var first = harness.Provider.CurrentSessionId!;

        await harness.Provider.StopAsync(Harness.Token);
        await harness.Provider.StartAsync(Harness.Token);

        ISyntheticSessions sessions = harness.Provider;
        Assert.Equal(1, sessions.ConfirmedGeneration("demo.uav-a", first));
        Assert.Equal(2, sessions.ConfirmedGeneration("demo.uav-a", harness.Provider.CurrentSessionId!));
        var read = harness.NextAsync();
        harness.Clock.Advance(harness.Provider.Period);
        Assert.Equal(Harness.Epoch.AddSeconds(1), (await read).SourceTimestamp);
    }

    [Fact]
    public async Task Fixture_sessions_are_confirmed_per_start()
    {
        await using var harness = await Harness.StartedAsync();
        ISyntheticSessions sessions = harness.Provider;
        var first = harness.Provider.CurrentSessionId!;

        await harness.Provider.StopAsync(Harness.Token);
        await harness.Provider.StartAsync(Harness.Token);

        Assert.Equal(1, sessions.ConfirmedGeneration("demo.uav-a", first));
        Assert.Equal(2, sessions.ConfirmedGeneration("demo.uav-a", harness.Provider.CurrentSessionId!));
    }

    [Fact]
    public async Task Equal_seed_start_and_inputs_replay_equal_events()
    {
        static async Task<List<string>> RunAsync()
        {
            await using var harness = await SimulationHarness.StartedAsync(seed: 11, paused: true);
            var seen = new List<IncomingReport>();
            await harness.StepAsync(3);
            seen.AddRange(await harness.TakeAsync(3));
            await harness.ScenarioAsync("late");
            await harness.StepAsync(12);
            await harness.ProcessedAsync(15);
            seen.AddRange(await harness.TakeAsync((int)harness.Counts.Emitted - 3));
            await harness.ControlAsync("reset");
            await harness.ScenarioAsync("normal");
            await harness.StepAsync(3);
            seen.AddRange(await harness.TakeAsync(3));
            return [.. seen.Select(Harness.Describe)];
        }

        Assert.Equal(await RunAsync(), await RunAsync());
    }

    [Fact]
    public async Task Sample_returns_report_data_without_publishing()
    {
        await using var harness = await SimulationHarness.StartedAsync(paused: true);

        var samples = (await harness.ControlAsync("sample", """{"count":3}""")).GetProperty("samples");
        await harness.StepAsync();
        var published = await harness.NextAsync();

        Assert.Equal(3, samples.GetArrayLength());
        Assert.True(JsonElement.DeepEquals(samples[0].GetProperty("data"), published.Data));
        Assert.Equal(1, harness.Counts.Attempted);
    }

    [Fact]
    public async Task Existing_operations_still_run()
    {
        await using var harness = await SimulationHarness.StartedAsync();

        var result = await harness.ExecuteAsync("a.generate-sample", """{"count":2}""", "unit-a");

        Assert.Equal(2, result.Output!.Value.GetProperty("samples").GetArrayLength());
    }

    [Fact]
    public async Task Simulation_outputs_satisfy_their_schemas()
    {
        await using var harness = await SimulationHarness.StartedAsync(paused: true);
        var catalog = await harness.Provider.LoadCatalogAsync(Harness.Token);
        (string Name, string Input)[] calls =
        [
            ("resume", "{}"), ("pause", "{}"), ("step", """{"count":1}"""), ("speed", """{"speed":0.1}"""),
            ("scenario", """{"scenario":"burst"}"""), ("reset", "{}"), ("sample", """{"count":20}"""), ("statistics", "{}"),
        ];

        foreach (var (name, input) in calls)
        {
            var output = await harness.ControlAsync(name, input);
            var reference = catalog.Operations!.Single(o => o.Id == "a.sim." + name).OutputSchema;
            var schema = catalog.Schemas.Single(s => s.SchemaId == reference.SchemaId);
            var validator = CorvusSchema.FromText(schema.Schema.GetRawText(), "urn:test:" + reference.SchemaId);
            Assert.True(validator.Validate(output).IsValid, name);
        }
    }
}
