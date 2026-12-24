using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Harness;
using Moav.Provider.Testing;

namespace Moav.Provider.Conformance.Tests.Standalone;

// The generic port behavior is checked by Moav.Provider.Testing; the facts here are specific to the synthetic sources.
public sealed class ProviderTests
{
    public static TheoryData<string> Providers => new() { "A", "B", "Station", "SyntheticUavA" };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Stop_before_start_releases_attached_reader(string kind) =>
        (await ProviderConformance.CheckStopBeforeStartAsync(Sources.Create(kind), cancellationToken: Token)).EnsurePassed();

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Cancellation_wakes_pending_reader(string kind) =>
        (await ProviderConformance.CheckCancellationAsync(Sources.Create(kind), cancellationToken: Token)).EnsurePassed();

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Shutdown_wakes_readers_and_disposed_sources_cannot_restart(string kind)
    {
        var run = Sources.Create(kind);
        (await ProviderConformance.CheckShutdownAsync(run, cancellationToken: Token)).EnsurePassed();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => run.Lifecycle.StartAsync(Token));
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
        CatalogAssertions.Immutable(catalog);

        await run.StartAsync(Token);
        await using var reader = run.Reports.ReadAsync(Token).GetAsyncEnumerator(Token);
        for (var i = 0; i < 3; i++)
        {
            var batch = await run.TickAsync(reader, Sources.Limit, Token);
            Assert.Equal(catalog.Entities.Select(e => e.Id).Order(), batch.Select(r => r.EntityId).Order());
            foreach (var report in batch)
            {
                Assert.Equal(source.ProviderId, report.ProviderId);
                ReportConformance.Check(catalog, report).EnsurePassed();
                Assert.True(compiled.TryGetReport(report.ProviderId, report.ReportId, out var plan));
                Assert.True(plan.Descriptor.EntityScoped);
                Assert.Null(plan.Schema.Validate(report.Data));
            }
        }

        await run.DisposeAsync();
        Assert.Equal(snapshot, JsonSerializer.Serialize(catalog));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Health_reports_activity_and_ignores_a_cancelled_start(string kind)
    {
        await using var run = Sources.Create(kind);
        Assert.Equal(SourceConnectivity.Initializing, Assert.Single(run.Health.Current.Sources).Connectivity);
        await run.StartAsync(Token);
        var active = Assert.Single(run.Health.Current.Sources);
        Assert.Equal(SourceConnectivity.Connected, active.Connectivity);
        Assert.Equal(SourceActivity.Active, active.Activity);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Replay_preserves_content_and_time_but_restart_changes_session(string kind)
    {
        await using var run = Sources.Create(kind);
        await using var replay = Sources.Create(kind);
        await run.StartAsync(Token);
        await replay.StartAsync(Token);
        await using var other = replay.Reports.ReadAsync(Token).GetAsyncEnumerator(Token);
        string? session = null;
        await using (var reader = run.Reports.ReadAsync(Token).GetAsyncEnumerator(Token))
        {
            for (var i = 1; i <= 4; i++)
            {
                var batch = await run.TickAsync(reader, Sources.Limit, Token);
                var again = await replay.TickAsync(other, Sources.Limit, Token);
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
        await using var restarted = run.Reports.ReadAsync(Token).GetAsyncEnumerator(Token);
        var next = (await run.TickAsync(restarted, Sources.Limit, Token))[0];
        Assert.NotNull(next.SourceSessionId);
        Assert.NotEqual(session, next.SourceSessionId);
    }
}
