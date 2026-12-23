using System.Text.Json;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA.Tests;

public sealed class CatalogTests
{
    private static readonly string FixturePath = Path.Combine(AppContext.BaseDirectory, "fixtures", "a-overview", "catalog.json");

    [Fact]
    public async Task Configured_catalog_is_loaded_per_provider_without_replacing_the_default()
    {
        var path = Path.GetTempFileName();
        try
        {
            var fixture = await File.ReadAllTextAsync(FixturePath, Harness.Token);
            await File.WriteAllTextAsync(path, fixture.Replace("demo-a-r1", "demo-a-r2", StringComparison.Ordinal), Harness.Token);
            await using var custom = new SyntheticUavAProvider(new SyntheticUavAOptions { CatalogPath = path });
            await using var standard = new SyntheticUavAProvider();

            Assert.Equal("demo-a-r2", (await custom.LoadCatalogAsync(Harness.Token)).Revision);
            Assert.Equal("demo-a-r1", (await standard.LoadCatalogAsync(Harness.Token)).Revision);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Catalog_is_the_shared_a_overview_fixture()
    {
        await using var provider = new SyntheticUavAProvider();
        var fixture = JsonSerializer.Deserialize<ProviderCatalog>(File.ReadAllText(FixturePath), MoavJson.Options)!;

        var catalog = await ((IMetadataProvider)provider).LoadCatalogAsync(Harness.Token);

        Assert.Equal("demo-a-r1", catalog.Revision);
        Assert.Equal(fixture.Revision, catalog.Revision);
        Assert.Equal(fixture.Sources.Select(s => (s.ProviderId, s.Revision)), catalog.Sources.Select(s => (s.ProviderId, s.Revision)));
        Assert.Equal(fixture.Entities, catalog.Entities);
        Assert.Equal(["unit-a", "unit-a2"], catalog.Entities.Select(e => e.Id));
        Assert.Equal(fixture.Reports.Select(r => (r.Id, r.SchemaId, r.SchemaVersion, r.ExpectedIntervalMs)),
            catalog.Reports.Select(r => (r.Id, r.SchemaId, r.SchemaVersion, r.ExpectedIntervalMs)));
        Assert.Equal(fixture.Signals.Select(s => (s.Id, s.ValuePath, s.ValueType)), catalog.Signals.Select(s => (s.Id, s.ValuePath, s.ValueType)));
        Assert.True(JsonElement.DeepEquals(Assert.Single(fixture.Schemas).Schema, Assert.Single(catalog.Schemas).Schema));
    }

    [Fact]
    public async Task Catalog_is_loaded_once_and_shared()
    {
        await using var first = new SyntheticUavAProvider();
        await using var second = new SyntheticUavAProvider();

        Assert.Same(await first.LoadCatalogAsync(Harness.Token), await second.LoadCatalogAsync(Harness.Token));
    }

    [Fact]
    public async Task Loading_the_catalog_honours_cancellation()
    {
        await using var provider = new SyntheticUavAProvider();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.LoadCatalogAsync(cancelled.Token).AsTask());
    }
}
