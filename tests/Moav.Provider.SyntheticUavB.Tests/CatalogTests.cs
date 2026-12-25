using System.Text.Json;
using System.Text.Json.Nodes;
using Moav.Application.Catalog;
using Moav.Contracts.Catalog;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;
using Moav.Provider.Testing;

namespace Moav.Provider.SyntheticUavB.Tests;

public sealed class CatalogTests
{
    private static readonly string SyntheticCatalog = Path.Combine(AppContext.BaseDirectory, "synthetic", "catalog.json");

    private static async Task<ProviderCatalog> LoadAsync(SyntheticUavBOptions? options = null)
    {
        await using var provider = new SyntheticUavBProvider(options);
        return await provider.LoadCatalogAsync(Harness.Token);
    }

    [Fact]
    public async Task Catalog_declares_the_inspection_report_of_unit_b()
    {
        var catalog = await LoadAsync();

        Assert.Empty(CatalogConformance.Check(catalog).Diagnostics);
        Assert.Equal("demo.uav-b", Assert.Single(catalog.Sources).ProviderId);
        Assert.Equal("unit-b", Assert.Single(catalog.Entities).Id);
        var report = Assert.Single(catalog.Reports);
        Assert.Equal("b.inspection", report.Id);
        Assert.True(report.EntityScoped);
        var score = catalog.Signals.Single(s => s.Id == "b.review-score");
        Assert.Equal("/summary/score", score.ValuePath);
        Assert.Equal("count", score.Unit);
        Assert.Equal(LogicalValueType.Int32, score.ValueType);
        Assert.Contains(catalog.Signals, s => s.ValuePath == "/samples" && s.ValueType == LogicalValueType.Array);
        Assert.Contains(catalog.Signals, s => s.ValuePath == "/labels" && s.ValueType == LogicalValueType.Array);
        CatalogCompiler.Compile(catalog, "test.adapter");
    }

    [Theory]
    [InlineData("b.sim.pause", "simulation.pause")]
    [InlineData("b.sim.resume", "simulation.resume")]
    [InlineData("b.sim.step", "simulation.step")]
    [InlineData("b.sim.reset", "simulation.reset")]
    [InlineData("b.sim.speed", "simulation.speed")]
    [InlineData("b.sim.scenario", "simulation.scenario")]
    [InlineData("b.sim.sample", "simulation.sample")]
    [InlineData("b.sim.statistics", "simulation.statistics")]
    public async Task Simulation_operations_are_declared(string id, string capability)
    {
        var operation = (await LoadAsync()).Operations!.Single(o => o.Id == id);

        Assert.Equal(1, operation.Version);
        Assert.Equal(OperationTargetRequirement.None, operation.Target.Requirement);
        Assert.Contains(capability, operation.Capabilities);
    }

    [Theory]
    [InlineData("b.sim.step", """{"count":1}""", true)]
    [InlineData("b.sim.step", """{"count":100}""", true)]
    [InlineData("b.sim.step", """{"count":0}""", false)]
    [InlineData("b.sim.step", """{"count":101}""", false)]
    [InlineData("b.sim.speed", """{"multiplier":0.1}""", true)]
    [InlineData("b.sim.speed", """{"multiplier":100}""", true)]
    [InlineData("b.sim.speed", """{"multiplier":0.05}""", false)]
    [InlineData("b.sim.speed", """{"multiplier":101}""", false)]
    [InlineData("b.sim.sample", """{"count":20}""", true)]
    [InlineData("b.sim.sample", """{"count":21}""", false)]
    [InlineData("b.sim.scenario", """{"scenario":"suppress-field"}""", true)]
    [InlineData("b.sim.scenario", """{"scenario":"chaos"}""", false)]
    public async Task Input_schemas_bound_the_controls(string id, string input, bool valid)
    {
        var catalog = CatalogCompiler.Compile(await LoadAsync(), "test.adapter");
        Assert.True(catalog.TryGetOperation("demo.uav-b", id, out var plan));
        using var document = JsonDocument.Parse(input);

        Assert.Equal(valid, plan.ValidateInput(document.RootElement) is null);
    }

    [Fact]
    public async Task Scenario_names_are_discoverable_from_the_schema()
    {
        var catalog = await LoadAsync();
        var schema = catalog.Schemas.Single(s => s.SchemaId == "b.sim.scenario.input").Schema;

        Assert.Equal(
            ["normal", "silent", "interrupted", "burst", "suppress-field", "duplicate", "late", "malformed", "null",
                "out-of-range", "no-source-time"],
            schema.GetProperty("properties").GetProperty("scenario").GetProperty("enum").EnumerateArray()
                .Select(e => e.GetString()!));
    }

    [Fact]
    public async Task Published_definition_matches_the_programmatic_catalog()
    {
        var built = JsonSerializer.SerializeToNode(await LoadAsync(), MoavJson.Options);
        var published = JsonNode.Parse(await File.ReadAllTextAsync(SyntheticCatalog, Harness.Token));

        Assert.True(
            JsonNode.DeepEquals(built, published),
            $"synthetic/demo.uav-b/catalog.json differs from the C# catalog, which is:\n{built!.ToJsonString()}");
    }

    [Fact]
    public async Task Catalog_path_overrides_the_programmatic_catalog()
    {
        var catalog = await LoadAsync(new SyntheticUavBOptions { CatalogPath = SyntheticCatalog });

        Assert.Equal((await LoadAsync()).Revision, catalog.Revision);
    }

    [Theory]
    [InlineData("\"b.sim.pause\"", "\"b.sim.launch\"")]
    [InlineData("\"demo.uav-b\"", "\"demo.other\"")]
    [InlineData("\"revision\"", "\"script\": \"x\", \"revision\"")]
    public async Task Unusable_catalog_files_are_refused(string find, string replace)
    {
        var path = Path.Combine(Path.GetTempPath(), $"uav-b-{Guid.NewGuid():N}.json");
        var text = await File.ReadAllTextAsync(SyntheticCatalog, Harness.Token);
        await File.WriteAllTextAsync(path, text.Replace(find, replace, StringComparison.Ordinal), Harness.Token);
        try
        {
            Assert.ThrowsAny<Exception>(() => new SyntheticUavBProvider(new SyntheticUavBOptions { CatalogPath = path }));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(0, 32)]
    [InlineData(86_400_001, 32)]
    [InlineData(1000, 0)]
    [InlineData(1000, 10_001)]
    public void Options_outside_their_ranges_are_refused(int intervalMs, int capacity) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SyntheticUavBProvider(new SyntheticUavBOptions { IntervalMs = intervalMs, BufferCapacity = capacity }));
}
