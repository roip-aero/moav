using Moav.Contracts.Errors;
using Moav.Contracts.Requests;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavB.Tests;

public sealed class ControlTests
{
    [Theory]
    [InlineData("silent", SourceConnectivity.Connected, SourceActivity.Silent)]
    [InlineData("interrupted", SourceConnectivity.Reconnecting, SourceActivity.Unavailable)]
    [InlineData("burst", SourceConnectivity.Connected, SourceActivity.Active)]
    public async Task Scenarios_set_health_and_normal_restores_it(
        string scenario, SourceConnectivity connectivity, SourceActivity activity)
    {
        await using var harness = await Harness.StartedAsync();
        ProviderHealthSnapshot? notified = null;
        harness.Provider.HealthChanged += (_, snapshot) => notified = snapshot;

        await harness.ControlAsync("b.sim.scenario", new { scenario });

        Assert.Equal((connectivity, activity), (harness.Health.Connectivity, harness.Health.Activity));
        await harness.ControlAsync("b.sim.scenario", new { scenario = "normal" });
        Assert.Equal(
            (SourceConnectivity.Connected, SourceActivity.Active), (harness.Health.Connectivity, harness.Health.Activity));
        Assert.Same(harness.Provider.Current, notified);
        Assert.Equal("active-normal", harness.Health.ReasonCode);
    }

    [Fact]
    public async Task Health_observer_sees_active_and_paused_scenario_changes()
    {
        await using var h = await Harness.StartedAsync();
        var reasons = new List<string?>();
        h.Provider.HealthChanged += (_, snapshot) => reasons.Add(snapshot.Sources[0].ReasonCode);
        await h.RunAsync("b.sim.scenario", new { scenario = "duplicate" });
        await h.RunAsync("b.sim.scenario", new { scenario = "malformed" });
        await h.RunAsync("b.sim.pause");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await h.RunAsync("b.sim.scenario", new { scenario = "normal" });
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
        var first = Task.Run(() => h.RunAsync("b.sim.pause"), Harness.Token);
        await entered.Task.WaitAsync(Harness.Guard, Harness.Token);
        try
        {
            for (var i = 0; i < 100; i++)
            {
                await h.RunAsync("b.sim.resume");
                await h.RunAsync("b.sim.pause");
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
    public async Task Pause_stops_production_until_stepped_or_resumed()
    {
        await using var harness = await Harness.StartedAsync();
        await harness.ControlAsync("b.sim.pause");
        Assert.Equal((SourceConnectivity.Connected, SourceActivity.Paused), (harness.Health.Connectivity, harness.Health.Activity));

        harness.Clock.Advance(harness.Provider.Period * 10);
        var read = harness.MoveNext();
        Assert.False(read.IsCompleted);
        await harness.ControlAsync("b.sim.step", new { count = 2 });
        var stepped = await harness.TakeAsync(2);
        await harness.ControlAsync("b.sim.resume");
        var resumed = await harness.RunPeriodsAsync(1);

        Assert.Equal(["b-1", "b-2"], stepped.Select(r => r.ObservationId));
        Assert.Equal("b-3", resumed[0].ObservationId);
        Assert.Equal(SourceActivity.Active, harness.Health.Activity);
    }

    [Fact]
    public async Task Interruption_leaves_the_stream_open_and_controls_keep_running()
    {
        await using var harness = await Harness.StartedAsync();
        await harness.ControlAsync("b.sim.scenario", new { scenario = "interrupted" });
        var read = harness.MoveNext();
        harness.Clock.Advance(harness.Provider.Period);
        await Harness.EventuallyAsync(() => harness.Counts.Suppressed == 1);
        Assert.False(read.IsCompleted);

        await harness.ControlAsync("b.sim.pause");
        Assert.Equal(SourceConnectivity.Reconnecting, harness.Health.Connectivity);
        await harness.ControlAsync("b.sim.statistics");
        await harness.ControlAsync("b.sim.scenario", new { scenario = "normal" });
        Assert.Equal(SourceActivity.Paused, harness.Health.Activity);
        await harness.ControlAsync("b.sim.step", new { count = 1 });

        Assert.Equal("b-2", (await harness.NextAsync()).ObservationId);
    }

    [Fact]
    public async Task Speed_accelerates_production()
    {
        await using var harness = await Harness.StartedAsync();
        var state = await harness.ControlAsync("b.sim.speed", new { multiplier = 10 });

        harness.Clock.Advance(harness.Provider.Period);
        var reports = await harness.TakeAsync(10);

        Assert.Equal(10, state.GetProperty("speed").GetDouble());
        Assert.Equal(Harness.Epoch.AddSeconds(10), reports[^1].SourceTimestamp);
    }

    [Fact]
    public async Task Sample_previews_events_without_producing_them()
    {
        await using var harness = await Harness.StartedAsync();

        var output = await harness.ControlAsync("b.sim.sample", new { count = 3 });
        var produced = await harness.RunPeriodsAsync(3);

        Assert.Equal(
            produced.Select(r => r.Data.GetRawText()),
            output.GetProperty("samples").EnumerateArray().Select(e => e.GetRawText()));
        Assert.Equal(3, harness.Counts.Attempted);
    }

    [Theory]
    [InlineData("b.sim.step", """{"count":1}""", ErrorCodes.ProviderFailure)]
    [InlineData("b.sim.step", """{"count":0}""", ErrorCodes.InputSchemaInvalid)]
    [InlineData("b.sim.step", """{"count":1.5}""", ErrorCodes.InputSchemaInvalid)]
    [InlineData("b.sim.speed", """{"multiplier":101}""", ErrorCodes.InputSchemaInvalid)]
    [InlineData("b.sim.sample", """{"count":21}""", ErrorCodes.InputSchemaInvalid)]
    [InlineData("b.sim.scenario", """{"scenario":"chaos"}""", ErrorCodes.InputSchemaInvalid)]
    [InlineData("b.sim.pause", """{"extra":1}""", ErrorCodes.InputSchemaInvalid)]
    [InlineData("b.sim.launch", "{}", ErrorCodes.UnknownOperation)]
    public async Task Invalid_requests_fail_without_effect(string operation, string input, string code)
    {
        await using var harness = await Harness.StartedAsync();
        using var document = System.Text.Json.JsonDocument.Parse(input);

        var result = await harness.RunAsync(operation, document.RootElement);

        Assert.Equal(code, result.Error!.Code);
        Assert.Equal(SourceActivity.Active, harness.Health.Activity);
    }

    [Theory]
    [InlineData("demo.uav-a", 1, null, ErrorCodes.UnknownOperation)]
    [InlineData("demo.uav-b", 2, null, ErrorCodes.UnknownOperation)]
    [InlineData("demo.uav-b", 1, "unit-b", ErrorCodes.TargetInvalid)]
    public async Task Wrong_origin_version_or_target_is_refused(string providerId, int version, string? entityId, string code)
    {
        await using var harness = await Harness.StartedAsync();
        using var document = System.Text.Json.JsonDocument.Parse("{}");

        var result = await harness.Provider.ExecuteAsync(
            new OperationInvocation("r", providerId, "b.sim.pause", version, entityId, document.RootElement),
            new Progress<RequestProgress>(),
            Harness.Token);

        Assert.Equal(code, result.Error!.Code);
        Assert.Equal(SourceActivity.Active, harness.Health.Activity);
    }

    [Fact]
    public async Task Controls_need_a_running_source()
    {
        await using var harness = new Harness();
        await harness.Provider.InitializeAsync(Harness.Token);

        var result = await harness.RunAsync("b.sim.pause");

        Assert.Equal(ErrorCodes.ProviderUnavailable, result.Error!.Code);
        await harness.ControlAsync("b.sim.statistics");
    }
}
