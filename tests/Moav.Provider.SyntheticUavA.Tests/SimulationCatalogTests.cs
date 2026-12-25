using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Contracts.Catalog;
using Moav.Provider.Abstractions;
using CorvusSchema = Corvus.Json.Validator.JsonSchema;

namespace Moav.Provider.SyntheticUavA.Tests;

public sealed class SimulationCatalogTests
{
    private static readonly string[] Scenarios =
    [
        "normal", "silent", "interrupted", "burst", "suppress-field", "duplicate", "late", "malformed", "null",
        "out-of-range", "no-source-time",
    ];

    [Fact]
    public void Fixture_is_the_default_dataset() =>
        Assert.Equal(SyntheticUavADataset.Fixture, new SyntheticUavAOptions().Dataset);

    [Fact]
    public async Task The_definition_is_valid_against_the_dataset_schema()
    {
        var schema = CorvusSchema.FromText(
            await File.ReadAllTextAsync(Synthetic("schemas", "dataset.schema.json"), Harness.Token),
            "urn:moav:synthetic:schema:dataset:1");
        using var definition = JsonDocument.Parse(
            await File.ReadAllTextAsync(Synthetic("demo.uav-a", "dataset.json"), Harness.Token));

        Assert.True(schema.Validate(definition.RootElement).IsValid);
        Assert.Equal(Scenarios, definition.RootElement.GetProperty("scenarios").EnumerateArray()
            .Select(s => s.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task The_catalog_compiles_and_describes_one_entity_and_the_level_signal()
    {
        var catalog = await CatalogAsync();

        CatalogCompiler.Compile(catalog, "test");
        Assert.Equal("demo-a-sim-r1", catalog.Revision);
        Assert.Equal("unit-a", Assert.Single(catalog.Entities).Id);
        Assert.Equal("a.overview", Assert.Single(catalog.Reports).Id);
        var level = catalog.Signals.Single(s => s.Id == "a.level");
        Assert.Equal(("/sampleLevel", "count"), (level.ValuePath, level.Unit));
    }

    [Fact]
    public async Task Simulation_operations_are_declared_and_the_existing_ones_kept()
    {
        var operations = (await CatalogAsync()).Operations!;

        Assert.Equal(
            ["a.generate-sample", "a.run-steps", "a.fail", "a.invalid-output", "a.acknowledge"],
            operations.Where(o => !o.Id.StartsWith("a.sim.", StringComparison.Ordinal)).Select(o => o.Id));
        string[] names = ["pause", "resume", "step", "reset", "speed", "scenario", "sample", "statistics"];
        foreach (var name in names)
        {
            var operation = operations.Single(o => o.Id == "a.sim." + name);
            Assert.Equal(1, operation.Version);
            Assert.Equal(OperationTargetRequirement.None, operation.Target.Requirement);
            Assert.Equal(["simulation." + name], operation.Capabilities);
        }
    }

    [Theory]
    [InlineData("a.sim.step", "count", 1, 100)]
    [InlineData("a.sim.speed", "speed", 0.1, 100)]
    [InlineData("a.sim.sample", "count", 1, 20)]
    public async Task Input_schemas_bound_their_numbers(string operationId, string property, double minimum, double maximum)
    {
        var bounds = (await InputAsync(operationId)).GetProperty("properties").GetProperty(property);

        Assert.Equal(minimum, bounds.GetProperty("minimum").GetDouble());
        Assert.Equal(maximum, bounds.GetProperty("maximum").GetDouble());
    }

    [Fact]
    public async Task Scenario_names_are_an_enum_of_the_input_schema()
    {
        var names = (await InputAsync("a.sim.scenario")).GetProperty("properties").GetProperty("scenario").GetProperty("enum");

        Assert.Equal(Scenarios, names.EnumerateArray().Select(n => n.GetString()));
    }

    [Fact]
    public void The_fixture_dataset_refuses_a_catalog_with_simulation_operations() =>
        Assert.Throws<InvalidOperationException>(() => new SyntheticUavAProvider(
            new SyntheticUavAOptions { CatalogPath = Synthetic("demo.uav-a", "catalog.json") }));

    private static string Synthetic(params string[] path) =>
        Path.Combine([AppContext.BaseDirectory, "synthetic", .. path]);

    private static async Task<ProviderCatalog> CatalogAsync()
    {
        await using var provider = new SyntheticUavAProvider(
            new SyntheticUavAOptions { Dataset = SyntheticUavADataset.Simulation });
        return await provider.LoadCatalogAsync(Harness.Token);
    }

    private static async Task<JsonElement> InputAsync(string operationId)
    {
        var catalog = await CatalogAsync();
        var reference = catalog.Operations!.Single(o => o.Id == operationId).InputSchema;
        return catalog.Schemas.Single(s => s.SchemaId == reference.SchemaId && s.Version == reference.Version).Schema;
    }
}
