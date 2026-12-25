using System.Text.Json;
using Corvus.Json.Validator;
using Moav.Application.Catalog;
using Moav.Contracts.Catalog;
using Moav.Provider.Abstractions;
using Moav.Provider.Testing;

namespace Moav.Provider.GroundStation.Tests;

public sealed class CatalogTests
{
    private static async Task<ProviderCatalog> LoadAsync()
    {
        await using var provider = new GroundStationProvider();
        return await provider.LoadCatalogAsync(Harness.Token);
    }

    [Fact]
    public async Task Catalog_declares_the_activity_report_of_desk_1()
    {
        var catalog = await LoadAsync();

        Assert.Empty(CatalogConformance.Check(catalog).Diagnostics);
        Assert.Equal("demo.station", Assert.Single(catalog.Sources).ProviderId);
        Assert.Equal("desk-1", Assert.Single(catalog.Entities).Id);
        var report = Assert.Single(catalog.Reports);
        Assert.Equal("station.activity", report.Id);
        Assert.True(report.EntityScoped);
        var depth = catalog.Signals.Single(s => s.Id == "station.depth");
        Assert.Equal(("/queueDepth", "count", LogicalValueType.Int32), (depth.ValuePath, depth.Unit, depth.ValueType));
        Assert.Equal(
            ["/counters", "/openViews", "/queueDepth", "/sessionState"],
            catalog.Signals.Select(s => s.ValuePath).Order(StringComparer.Ordinal));
        CatalogCompiler.Compile(catalog, "test.adapter");
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("step")]
    [InlineData("reset")]
    [InlineData("speed")]
    [InlineData("scenario")]
    [InlineData("sample")]
    [InlineData("statistics")]
    public async Task Simulation_operations_are_declared(string name)
    {
        var operation = (await LoadAsync()).Operations!.Single(o => o.Id == $"station.sim.{name}");

        Assert.Equal(1, operation.Version);
        Assert.Equal("demo.station", operation.ProviderId);
        Assert.Equal(OperationTargetRequirement.None, operation.Target.Requirement);
        Assert.Contains($"simulation.{name}", operation.Capabilities);
    }

    [Theory]
    [InlineData("step", """{"count":1}""", true)]
    [InlineData("step", """{"count":100}""", true)]
    [InlineData("step", """{"count":0}""", false)]
    [InlineData("step", """{"count":101}""", false)]
    [InlineData("speed", """{"multiplier":0.1}""", true)]
    [InlineData("speed", """{"multiplier":100}""", true)]
    [InlineData("speed", """{"multiplier":0.05}""", false)]
    [InlineData("speed", """{"multiplier":101}""", false)]
    [InlineData("sample", """{"count":1}""", true)]
    [InlineData("sample", """{"count":20}""", true)]
    [InlineData("sample", """{"count":0}""", false)]
    [InlineData("sample", """{"count":21}""", false)]
    [InlineData("scenario", """{"scenario":"suppress-field"}""", true)]
    [InlineData("scenario", """{"scenario":"chaos"}""", false)]
    public async Task Input_schemas_bound_the_controls(string name, string input, bool valid)
    {
        var catalog = CatalogCompiler.Compile(await LoadAsync(), "test.adapter");
        Assert.True(catalog.TryGetOperation("demo.station", $"station.sim.{name}", out var plan));
        using var document = JsonDocument.Parse(input);

        Assert.Equal(valid, plan.ValidateInput(document.RootElement) is null);
    }

    [Fact]
    public async Task Scenario_names_are_discoverable_from_the_schema()
    {
        var schema = (await LoadAsync()).Schemas.Single(s => s.SchemaId == "station.sim.scenario.input").Schema;

        Assert.Equal(
            ["normal", "silent", "interrupted", "burst", "suppress-field", "duplicate", "late", "malformed", "null",
                "out-of-range", "no-source-time"],
            schema.GetProperty("properties").GetProperty("scenario").GetProperty("enum").EnumerateArray()
                .Select(e => e.GetString()!));
    }

    [Fact]
    public async Task Activity_script_conforms_to_its_schema()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "synthetic");
        var schema = JsonSchema.FromText(
            await File.ReadAllTextAsync(Path.Combine(directory, "script.schema.json"), Harness.Token),
            "https://moav.invalid/station-script.schema.json");
        using var script = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(directory, "script.json"), Harness.Token));

        Assert.True(schema.Validate(script.RootElement).IsValid);
    }

    [Theory]
    [InlineData(0, 32)]
    [InlineData(86_400_001, 32)]
    [InlineData(1000, 0)]
    [InlineData(1000, 10_001)]
    public void Options_outside_their_ranges_are_refused(int intervalMs, int capacity) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new GroundStationProvider(new GroundStationOptions { IntervalMs = intervalMs, BufferCapacity = capacity }));
}
