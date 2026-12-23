using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Harness;

namespace Moav.Provider.Conformance.Tests.Standalone;

public sealed class ProviderTests
{
    public static TheoryData<string> Providers => new() { "A", "B", "Station", "SyntheticUavA" };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Cancellation_wakes_pending_reader(string kind)
    {
        await using var run = Sources.Create(kind);
        await run.Lifecycle.InitializeAsync(Token);
        await VerifyCancellation();
        await run.Lifecycle.StartAsync(Token);
        await VerifyCancellation();

        async Task VerifyCancellation()
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            await using var reader = run.Stream.ReadAsync(cancel.Token).GetAsyncEnumerator(Token);
            var pending = reader.MoveNextAsync().AsTask();
            Assert.False(pending.IsCompleted);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), Token));
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Reader_attaches_before_start_and_disposal_wakes_it(string kind)
    {
        await using var run = Sources.Create(kind);
        await run.Lifecycle.InitializeAsync(Token);
        await using var reader = run.Stream.ReadAsync(Token).GetAsyncEnumerator(Token);
        var pending = reader.MoveNextAsync().AsTask();
        Assert.False(pending.IsCompleted);
        await run.Lifecycle.StartAsync(Token);
        await run.Advance(Token);
        Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(5), Token));
        for (var i = 1; i < run.ReportsPerTick; i++)
        {
            Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Token));
        }

        pending = reader.MoveNextAsync().AsTask();
        Assert.False(pending.IsCompleted);
        await run.DisposeAsync();
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal(SourceConnectivity.Stopped, Assert.Single(run.Health.Current.Sources).Connectivity);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Payload_survives_later_emissions_stop_and_disposal(string kind)
    {
        await using var run = Sources.Create(kind);
        await run.StartAsync(Token);
        await using var reader = run.Stream.ReadAsync(Token).GetAsyncEnumerator(Token);
        var first = (await run.TickAsync(reader, Token))[0];
        var original = first.Data.GetRawText();
        await run.TickAsync(reader, Token);
        await run.Lifecycle.StopAsync(Token);
        await run.DisposeAsync();
        Assert.Equal(original, first.Data.GetRawText());
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Catalog_is_immutable_and_covers_each_emission(string kind)
    {
        await using var run = Sources.Create(kind);
        var catalog = await run.Metadata.LoadCatalogAsync(Token);
        var snapshot = JsonSerializer.Serialize(catalog);
        var compiled = CatalogCompiler.Compile(catalog, "test.adapter");
        var source = Assert.Single(catalog.Sources);
        Assert.NotEmpty(source.Revision);
        Frozen(catalog.Sources);
        Frozen(catalog.Entities);
        Frozen(catalog.Reports);
        Frozen(catalog.Signals);
        Frozen(catalog.Schemas);
        Frozen(source.Capabilities);
        foreach (var signal in catalog.Signals)
        {
            Frozen(signal.CategoryPath);
            Frozen(signal.Tags);
            if (signal.EnumValues is { } values)
            {
                Frozen(values);
            }
        }

        await run.StartAsync(Token);
        await using var reader = run.Stream.ReadAsync(Token).GetAsyncEnumerator(Token);
        for (var i = 0; i < 3; i++)
        {
            var batch = await run.TickAsync(reader, Token);
            Assert.Equal(catalog.Entities.Select(e => e.Id).Order(), batch.Select(r => r.EntityId).Order());
            foreach (var report in batch)
            {
                Assert.Equal(source.ProviderId, report.ProviderId);
                Assert.NotNull(report.EntityId);
                Assert.True(compiled.HasEntity(report.ProviderId, report.EntityId));
                Assert.True(compiled.TryGetReport(report.ProviderId, report.ReportId, out var plan));
                Assert.True(plan.Descriptor.EntityScoped);
                Assert.Equal(plan.Descriptor.SchemaVersion, report.SchemaVersion);
                Assert.Null(plan.Schema.Validate(report.Data));
            }
        }

        await run.DisposeAsync();
        Assert.Equal(snapshot, JsonSerializer.Serialize(catalog));
    }

    private static void Frozen<T>(IReadOnlyList<T> items)
    {
        if (items is IList<T> list)
        {
            Assert.Throws<NotSupportedException>(list.Clear);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Lifecycle_publishes_health_and_ends_pending_reads(string kind)
    {
        await using var run = Sources.Create(kind);
        var changes = new List<SourceHealth>();
        run.Health.HealthChanged += (_, snapshot) => changes.Add(Assert.Single(snapshot.Sources));
        Assert.Equal(SourceConnectivity.Initializing, Assert.Single(run.Health.Current.Sources).Connectivity);
        await run.Lifecycle.InitializeAsync(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Lifecycle.StartAsync(new CancellationToken(true)));
        await run.Lifecycle.StartAsync(Token);
        await run.Lifecycle.StartAsync(Token);
        var active = Assert.Single(run.Health.Current.Sources);
        Assert.Equal(SourceConnectivity.Connected, active.Connectivity);
        Assert.Equal(SourceActivity.Active, active.Activity);
        Assert.Equal(active, changes[^1]);
        await using var reader = run.Stream.ReadAsync(Token).GetAsyncEnumerator(Token);
        var pending = reader.MoveNextAsync().AsTask();
        await run.Lifecycle.StopAsync(Token);
        await run.Lifecycle.StopAsync(Token);
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5), Token));
        var stopped = Assert.Single(run.Health.Current.Sources);
        Assert.Equal(SourceConnectivity.Stopped, stopped.Connectivity);
        Assert.Equal(SourceActivity.Unavailable, stopped.Activity);
        Assert.Equal(stopped, changes[^1]);
        await run.Lifecycle.ReleaseAsync(Token);
        await run.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => run.Lifecycle.StartAsync(Token));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Replay_preserves_content_and_time_but_restart_changes_session(string kind)
    {
        await using var run = Sources.Create(kind);
        await using var replay = Sources.Create(kind);
        await run.StartAsync(Token);
        await replay.StartAsync(Token);
        await using var other = replay.Stream.ReadAsync(Token).GetAsyncEnumerator(Token);
        string? session = null;
        await using (var reader = run.Stream.ReadAsync(Token).GetAsyncEnumerator(Token))
        {
            for (var i = 1; i <= 4; i++)
            {
                var batch = await run.TickAsync(reader, Token);
                var again = await replay.TickAsync(other, Token);
                session ??= batch[0].SourceSessionId;
                Assert.False(string.IsNullOrEmpty(session));
                foreach (var (left, right) in batch.Zip(again))
                {
                    Assert.Equal(session, left.SourceSessionId);
                    Assert.Equal(Sources.Epoch.AddSeconds(i), left.SourceTimestamp);
                    Assert.Equal(left.SourceTimestamp, right.SourceTimestamp);
                    Assert.Equal(left.EntityId, right.EntityId);
                    Assert.Equal(left.ObservationId, right.ObservationId);
                    Assert.True(JsonElement.DeepEquals(left.Data, right.Data));
                }
            }
        }

        await run.Lifecycle.StopAsync(Token);
        await run.Lifecycle.StartAsync(Token);
        await using var restarted = run.Stream.ReadAsync(Token).GetAsyncEnumerator(Token);
        var next = (await run.TickAsync(restarted, Token))[0];
        Assert.NotNull(next.SourceSessionId);
        Assert.NotEqual(session, next.SourceSessionId);
    }
}
