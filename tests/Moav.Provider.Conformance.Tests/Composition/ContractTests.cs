using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Harness;
using Moav.Provider.Conformance.Tests.Testing;
using Moav.Provider.Testing;

namespace Moav.Provider.Conformance.Tests.Composition;

public sealed partial class CompositionTests
{
    private static ProviderUnderTest Combined(Trio trio) =>
        new(trio.Demo, trio.Demo, trio.Demo, trio.Demo)
        {
            Advance = async token =>
            {
                await trio.A.StepAsync(token);
                await trio.B.StepAsync(token);
                await trio.Station.StepAsync(token);
            },
            ReportsPerTick = 3,
        };

    private static ProviderUnderTest Combined(RealTrio trio) =>
        new(trio.Demo, trio.Demo, trio.Demo, trio.Demo)
        {
            Advance = _ =>
            {
                trio.Advance();
                return Task.CompletedTask;
            },
            ReportsPerTick = 3,
        };

    [Fact]
    public async Task Combined_provider_passes_every_conformance_check()
    {
        var trios = new List<RealTrio>();
        ProviderUnderTest Create()
        {
            trios.Add(new RealTrio());
            return Combined(trios[^1]);
        }

        try
        {
            var options = new ProviderConformanceOptions { SchemaValidator = SchemaValidators.For(Create()) };

            var result = await ProviderConformance.CheckAsync(Create, options, Token);

            Assert.Empty(result.Diagnostics);
        }
        finally
        {
            foreach (var trio in trios)
            {
                await trio.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Interruption_and_activity_are_local_to_B()
    {
        await using var trio = new Trio();
        await using var run = Combined(trio);
        var changes = new List<ProviderHealthSnapshot>();
        run.Health.HealthChanged += (_, change) => changes.Add(change);
        await run.StartAsync(Token);
        await using var reader = run.Reports.ReadAsync(Token).GetAsyncEnumerator(Token);
        var before = (await run.TickAsync(reader, Sources.Limit, Token)).ToDictionary(r => r.ProviderId);
        var healthy = run.Health.Current;
        Assert.False(trio.Demo.IsDegraded);
        trio.B.Interrupt();
        Assert.True(trio.Demo.IsDegraded);
        Assert.Equal(SourceConnectivity.Reconnecting, changes[^1].Sources[1].Connectivity);
        Assert.Equal(healthy.Sources[0], changes[^1].Sources[0]);
        Assert.Equal(healthy.Sources[2], changes[^1].Sources[2]);
        await run.Advance(Token);
        var during = new[] { await Next(reader), await Next(reader) };
        Assert.Equal(["demo.station", "demo.uav-a"], during.Select(r => r.ProviderId).Order());
        trio.B.Resume();
        Assert.False(trio.Demo.IsDegraded);
        var after = await run.TickAsync(reader, Sources.Limit, Token);
        Assert.Equal(before.Keys.Order(), after.Select(r => r.ProviderId).Order());
        foreach (var report in during.Concat(after))
        {
            Assert.Equal(before[report.ProviderId].SourceSessionId, report.SourceSessionId);
        }

        Assert.All(after, r => Assert.Equal("slot-3", r.ObservationId));
        trio.B.Pause();
        Assert.False(trio.Demo.IsDegraded);
        Assert.Equal(SourceActivity.Paused, changes[^1].Sources[1].Activity);
        await trio.B.StepAsync(Token);
        trio.B.Silence();
        Assert.True(trio.Demo.IsDegraded);
        Assert.Equal(SourceActivity.Silent, changes[^1].Sources[1].Activity);
        Assert.Equal(Sources.Epoch.AddSeconds(4), changes[^1].Sources[1].ChangedAt);
        Assert.Equal(SourceConnectivity.Connected, changes[^1].Sources[1].Connectivity);
    }

    [Fact]
    public async Task Concurrent_starts_share_a_child_failure()
    {
        await using var trio = new Trio();
        await trio.Demo.InitializeAsync(Token);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        trio.B.StartGate = gate.Task;
        var first = trio.Demo.StartAsync(Token);
        var second = trio.Demo.StartAsync(Token);
        gate.SetException(new IOException("Synthetic start failure"));
        await Assert.ThrowsAsync<IOException>(() => first);
        await Assert.ThrowsAsync<IOException>(() => second);
        Assert.Equal(1, trio.B.Starts);
    }

    [Fact]
    public async Task Concurrent_starts_share_one_start_and_release_waits()
    {
        await using var trio = new Trio();
        await trio.Demo.InitializeAsync(Token);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        trio.B.StartGate = gate.Task;
        var first = trio.Demo.StartAsync(Token);
        var second = trio.Demo.StartAsync(Token);
        var release = trio.Demo.ReleaseAsync(Token);
        var premature = release.IsCompleted;
        gate.SetResult();
        await Task.WhenAll(first, second, release).WaitAsync(Limit, Token);
        Assert.False(premature);
        Assert.Equal(1, trio.B.Starts);
        Assert.Equal(0, trio.Demo.ActiveWorkers);
    }

    [Fact]
    public async Task Cancelled_stop_preserves_the_running_session()
    {
        await using var trio = new RealTrio();
        await using var run = Combined(trio);
        await run.StartAsync(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Lifecycle.StopAsync(new CancellationToken(true)));
        await run.Lifecycle.StartAsync(Token);
        Assert.Equal(3, trio.Demo.ActiveWorkers);
        await using var reader = run.Reports.ReadAsync(Token).GetAsyncEnumerator(Token);
        await run.TickAsync(reader, Sources.Limit, Token);
    }

    [Fact]
    public async Task Reader_cancellation_before_and_after_start_and_pending_shutdown()
    {
        await using var trio = new RealTrio();
        await using var run = Combined(trio);
        await run.Lifecycle.InitializeAsync(Token);
        await CancelRead();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Lifecycle.StartAsync(new CancellationToken(true)));
        await using var reader = run.Reports.ReadAsync(Token).GetAsyncEnumerator(Token);
        var pending = reader.MoveNextAsync().AsTask();
        Assert.False(pending.IsCompleted);
        await run.Lifecycle.StartAsync(Token);
        await run.Lifecycle.StartAsync(Token);
        trio.A.Advance();
        Assert.True(await pending.WaitAsync(Limit, Token));
        await reader.DisposeAsync();
        await CancelRead();
        await using var idle = run.Reports.ReadAsync(Token).GetAsyncEnumerator(Token);
        pending = idle.MoveNextAsync().AsTask();
        await run.DisposeAsync();
        Assert.False(await pending.WaitAsync(Limit, Token));
        Assert.Equal(0, trio.Demo.ActiveWorkers);
        Assert.All(run.Health.Current.Sources, s => Assert.Equal(SourceConnectivity.Stopped, s.Connectivity));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => run.Lifecycle.StartAsync(Token));

        async Task CancelRead()
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            await using var waiting = run.Reports.ReadAsync(cancel.Token).GetAsyncEnumerator(Token);
            var read = waiting.MoveNextAsync().AsTask();
            Assert.False(read.IsCompleted);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Limit, Token));
        }
    }

    [Fact]
    public async Task Immutable_catalog_covers_replay_and_restart_by_origin()
    {
        await using var trio = new RealTrio();
        await using var other = new RealTrio();
        await using var run = Combined(trio);
        await using var replay = Combined(other);
        var catalog = await run.Metadata.LoadCatalogAsync(Token);
        CatalogAssertions.Immutable(catalog);
        var snapshot = JsonSerializer.Serialize(catalog);
        Assert.Equal(["a-sim-r1", "demo-b-r1", "demo-station-r1"], catalog.Sources.Select(s => s.Revision));
        var compiled = CatalogCompiler.Compile(catalog, "test.adapter");
        await run.StartAsync(Token);
        await replay.StartAsync(Token);
        await using var reader = run.Reports.ReadAsync(Token).GetAsyncEnumerator(Token);
        await using var second = replay.Reports.ReadAsync(Token).GetAsyncEnumerator(Token);
        var first = await run.TickAsync(reader, Sources.Limit, Token);
        var original = first[0].Data.GetRawText();
        var again = (await replay.TickAsync(second, Sources.Limit, Token)).ToDictionary(r => r.ProviderId);
        Assert.Equal(catalog.Sources.Select(s => s.ProviderId).Order(), first.Select(r => r.ProviderId).Order());
        foreach (var report in first)
        {
            var match = again[report.ProviderId];
            Assert.Equal(match.SourceTimestamp, report.SourceTimestamp);
            Assert.Equal(match.ObservationId, report.ObservationId);
            Assert.True(JsonElement.DeepEquals(match.Data, report.Data));
            Assert.NotNull(report.EntityId);
            Assert.True(compiled.HasEntity(report.ProviderId, report.EntityId));
            Assert.True(compiled.TryGetReport(report.ProviderId, report.ReportId, out var plan));
            Assert.Equal(plan.Descriptor.SchemaVersion, report.SchemaVersion);
            Assert.Null(plan.Schema.Validate(report.Data));
        }

        var pending = reader.MoveNextAsync().AsTask();
        await run.Lifecycle.StopAsync(Token);
        await run.Lifecycle.StopAsync(Token);
        Assert.False(await pending.WaitAsync(Limit, Token));
        await run.Lifecycle.StartAsync(Token);
        await using var restarted = run.Reports.ReadAsync(Token).GetAsyncEnumerator(Token);
        foreach (var next in await run.TickAsync(restarted, Sources.Limit, Token))
        {
            Assert.NotNull(next.SourceSessionId);
            Assert.NotEqual(first.Single(r => r.ProviderId == next.ProviderId).SourceSessionId, next.SourceSessionId);
        }

        await run.DisposeAsync();
        Assert.Equal(original, first[0].Data.GetRawText());
        Assert.Equal(snapshot, JsonSerializer.Serialize(catalog));
    }
}
