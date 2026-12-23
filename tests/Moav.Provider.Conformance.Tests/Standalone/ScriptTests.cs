using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Fakes;
using Moav.Provider.Conformance.Tests.Harness;

namespace Moav.Provider.Conformance.Tests.Standalone;

public sealed class ScriptTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("Station")]
    public async Task Script_has_exact_counts_order_and_schema_outcomes(string kind)
    {
        await using var source = Sources.Fake(kind);
        var catalog = await source.LoadCatalogAsync(Token);
        var compiled = CatalogCompiler.Compile(catalog, "test.adapter");
        var count = Assert.Single(catalog.Signals, s => s.Unit == "count");
        Assert.True(compiled.TryGetReport(count.ProviderId, count.ReportId, out var plan));
        Assert.True(compiled.TryGetSignal(count.ProviderId, count.Id, out var signal));
        await source.InitializeAsync(Token);
        await source.StartAsync(Token);
        await using var reader = source.ReadAsync(Token).GetAsyncEnumerator(Token);
        async Task<IncomingReport> Next()
        {
            Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Token));
            return reader.Current;
        }

        await source.StepAsync(Token, Injection.Suppress);
        await source.StepAsync(Token, Injection.Duplicate);
        var original = await Next();
        var duplicate = await Next();
        Assert.Equal("slot-2", original.ObservationId);
        signal.ValuePointer.Resolve(original.Data, out var measurement);
        Assert.Equal(19, measurement.GetInt32());
        Assert.Equal(original.SourceTimestamp, duplicate.SourceTimestamp);
        Assert.Equal(original.SourceSessionId, duplicate.SourceSessionId);
        Assert.Equal(original.ObservationId, duplicate.ObservationId);
        Assert.True(JsonElement.DeepEquals(original.Data, duplicate.Data));

        await source.StepAsync(Token, Injection.Delay);
        await source.StepAsync(Token);
        Assert.Equal(Sources.Epoch.AddSeconds(4), (await Next()).SourceTimestamp);
        Assert.Equal(Sources.Epoch.AddSeconds(3), (await Next()).SourceTimestamp);

        await source.StepAsync(Token, Injection.Malformed);
        Assert.NotNull(plan.Schema.Validate((await Next()).Data));
        await source.StepAsync(Token, Injection.Null);
        var permitted = await Next();
        Assert.Null(plan.Schema.Validate(permitted.Data));
        signal.ValuePointer.Resolve(permitted.Data, out var value);
        Assert.Equal(JsonValueKind.Null, value.ValueKind);
        await source.StepAsync(Token, Injection.OmitTime);
        Assert.Null((await Next()).SourceTimestamp);

        source.Pause();
        await source.StepAsync(Token);
        Assert.Equal(SourceActivity.Paused, source.Current.Sources[0].Activity);
        source.Silence();
        await source.StepAsync(Token);
        Assert.Equal(SourceActivity.Silent, source.Current.Sources[0].Activity);
        Assert.Equal(SourceConnectivity.Connected, source.Current.Sources[0].Connectivity);
        source.Interrupt();
        await source.StepAsync(Token);
        Assert.Equal(SourceConnectivity.Reconnecting, source.Current.Sources[0].Connectivity);
        source.Resume();
        var burst = source.BurstAsync(4, Token);
        Assert.False(burst.IsCompleted);
        for (var i = 11; i <= 14; i++)
        {
            Assert.Equal($"slot-{i}", (await Next()).ObservationId);
        }

        await burst.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(new ScriptCounts(14, 4, 11, 1, 1, 1), source.Counts);
        await source.StopAsync(Token);
        Assert.False(await reader.MoveNextAsync());
    }

    [Fact]
    public async Task Blocked_A_and_interrupted_B_leave_station_independent()
    {
        await using var a = Sources.Fake("A");
        await using var b = Sources.Fake("B");
        await using var station = Sources.Fake("Station");
        var catalogs = new List<ProviderCatalog>();
        foreach (var source in new[] { a, b, station })
        {
            catalogs.Add(await source.LoadCatalogAsync(Token));
            await source.InitializeAsync(Token);
            await source.StartAsync(Token);
        }

        Assert.Distinct(catalogs.Select(c => c.Revision));
        Assert.Distinct(catalogs.Select(c => Assert.Single(c.Sources).ProviderId));
        Assert.Distinct(catalogs.Select(c => Assert.Single(c.Signals, s => s.Unit == "count").Id));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var blocked = a.BurstAsync(3, cancel.Token);
        Assert.False(blocked.IsCompleted);
        b.Interrupt();
        await b.StepAsync(Token);
        await station.StepAsync(Token);
        Assert.Equal(SourceActivity.Active, a.Current.Sources[0].Activity);
        Assert.Equal(SourceActivity.Active, station.Current.Sources[0].Activity);
        Assert.Equal(0, b.Counts.Emitted);
        await using var reader = station.ReadAsync(Token).GetAsyncEnumerator(Token);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(Sources.Epoch.AddSeconds(1), reader.Current.SourceTimestamp);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        Assert.Equal(2, a.Counts.Emitted);
    }
}
