using System.Text.Json;
using Corvus.Json.Validator;
using Moav.Application.Catalog;
using Moav.Provider.Abstractions;
using Moav.Provider.Testing;

namespace Moav.Provider.Benchmark.Tests;

public sealed class CatalogTests
{
    private static readonly string Synthetic = Path.Combine(AppContext.BaseDirectory, "synthetic");

    private static async Task<ProviderCatalog> LoadAsync()
    {
        await using var provider = new BenchmarkProvider();
        return await provider.LoadCatalogAsync(Harness.Token);
    }

    [Fact]
    public async Task Catalog_has_the_benchmark_shape()
    {
        var catalog = await LoadAsync();

        Assert.Empty(CatalogConformance.Check(catalog).Diagnostics);
        Assert.Equal("demo.benchmark", Assert.Single(catalog.Sources).ProviderId);
        Assert.Null(catalog.Operations);
        Assert.Equal(100, catalog.Reports.Count);
        Assert.Equal(5000, catalog.Signals.Count);
        Assert.Equal(2, catalog.Schemas.Count);
        var shapes = catalog.Reports
            .GroupBy(r => (Signals: catalog.Signals.Count(s => s.ReportId == r.Id), r.ExpectedIntervalMs))
            .ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(new() { [(25, 200)] = 50, [(75, 1000)] = 50 }, shapes);
        CatalogCompiler.Compile(catalog, "test.adapter");
    }

    [Fact]
    public async Task Benchmark_source_is_read_only()
    {
        await using var provider = new BenchmarkProvider();

        Assert.IsNotAssignableFrom<IOperationExecutor>(provider);
    }

    [Fact]
    public async Task Definition_conforms_to_its_schema()
    {
        var schema = JsonSchema.FromText(
            await File.ReadAllTextAsync(Path.Combine(Synthetic, "definition.schema.json"), Harness.Token),
            "https://moav.invalid/benchmark-definition.schema.json");
        using var definition = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(Synthetic, "definition.json"), Harness.Token));

        Assert.True(schema.Validate(definition.RootElement).IsValid);
    }

    [Theory]
    [InlineData("\"demo.benchmark\"", "\"demo.other\"")]
    [InlineData("\"revision\"", "\"script\": \"x\", \"revision\"")]
    [InlineData("\"ratePerSecond\": 5", "\"ratePerSecond\": 0")]
    [InlineData("\"presentPerReport\": 25", "\"presentPerReport\": 26")]
    public async Task Unusable_definition_files_are_refused(string find, string replace)
    {
        var path = Path.Combine(Path.GetTempPath(), $"benchmark-{Guid.NewGuid():N}.json");
        var text = await File.ReadAllTextAsync(Path.Combine(Synthetic, "definition.json"), Harness.Token);
        Assert.Contains(find, text, StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, text.Replace(find, replace, StringComparison.Ordinal), Harness.Token);
        try
        {
            Assert.ThrowsAny<Exception>(() => new BenchmarkProvider(new BenchmarkOptions { DefinitionPath = path }));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100_001)]
    public void Buffer_capacity_outside_its_range_is_refused(int capacity) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new BenchmarkProvider(new BenchmarkOptions { BufferCapacity = capacity }));
}
