using System.Text.Json;
using System.Text.Json.Nodes;
using Moav.Simulation.Generators;
using CorvusSchema = Corvus.Json.Validator.JsonSchema;

namespace Moav.Simulation.Tests;

public sealed class DefinitionTests
{
    private const string Report = "$.entities[0].reports[0]";
    private const string Properties = Report + ".data.properties";

    private static readonly Lazy<CorvusSchema> Schema = new(() => CorvusSchema.FromText(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", "dataset.schema.json")),
        "urn:moav:synthetic:schema:dataset:1"));

    private static bool SchemaAccepts(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Schema.Value.Validate(document.RootElement).IsValid;
    }

    [Fact]
    public void The_registered_generator_types_are_exactly_the_listed_ones()
    {
        string[] expected =
        [
            "constant", "uniform", "boundedWalk", "periodic", "ramp", "counter", "toggle", "weightedEnum", "sequence",
            "timestamp", "array", "object", "null",
        ];

        Assert.Equal(expected, GeneratorTypes.All);
    }

    [Fact]
    public void A_valid_document_passes_the_loader_and_the_schema()
    {
        Assert.True(SchemaAccepts(Datasets.Full));

        var definition = Datasets.Load();

        Assert.Equal("test-r1", definition.DatasetRevision);
        Assert.Equal(3, definition.Scenarios["mixed"].Behaviors.Count);
        Assert.Equal("/noise", definition.Entities[0].Reports[0].GeneratorFields["noise"]);
    }

    /// <summary>Each case edits one member of the valid document: (object path, member, new JSON or null to remove).</summary>
    [Theory]
    [InlineData("", "datasetRevision", null, "$.datasetRevision")]
    [InlineData("", "extra", "1", "$.extra")]
    [InlineData("entities/0", "id", "\"a/b\"", "$.entities[0].id")]
    [InlineData("entities/0/reports/0", "periodMs", "0", Report + ".periodMs")]
    [InlineData("entities/0/reports/0/data/properties/fixed", "type", "\"expression\"", Properties + ".fixed.type")]
    [InlineData("entities/0/reports/0/data/properties/fixed", "expression", "\"1+1\"", Properties + ".fixed.expression")]
    [InlineData("entities/0/reports/0/data/properties/noise", "min", "\"10\"", Properties + ".noise.min")]
    [InlineData("entities/0/reports/0/data/properties/noise", "decimals", "11", Properties + ".noise.decimals")]
    [InlineData("entities/0/reports/0/data/properties/level", "maxStep", "0", Properties + ".level.maxStep")]
    [InlineData("entities/0/reports/0/data/properties/wave", "periodSamples", "1", Properties + ".wave.periodSamples")]
    [InlineData("entities/0/reports/0/data/properties/climb", "steps", "2.5", Properties + ".climb.steps")]
    [InlineData("entities/0/reports/0/data/properties/count", "step", "-1", Properties + ".count.step")]
    [InlineData("entities/0/reports/0/data/properties/flag", "probability", "1.5", Properties + ".flag.probability")]
    [InlineData("entities/0/reports/0/data/properties/phase", "choices", "[]", Properties + ".phase.choices")]
    [InlineData("entities/0/reports/0/data/properties/script", "values", null, Properties + ".script.values")]
    [InlineData("entities/0/reports/0/data/properties/samples", "maxLength", "1001", Properties + ".samples.maxLength")]
    [InlineData("scenarios/1/behaviors/0", "type", "\"explode\"", "$.scenarios[1].behaviors[0].type")]
    [InlineData("scenarios/1/behaviors/0", "probability", "2", "$.scenarios[1].behaviors[0].probability")]
    [InlineData("scenarios/1/behaviors/0", "target", null, "$.scenarios[1].behaviors[0].field")]
    [InlineData("scenarios/1/behaviors/1", "delayBy", null, "$.scenarios[1].behaviors[1].delayBy")]
    [InlineData("scenarios/1/behaviors/1", "copies", "2", "$.scenarios[1].behaviors[1].copies")]
    [InlineData("scenarios/1/behaviors/2", "durationMs", null, "$.scenarios[1].behaviors[2].repeatEveryMs")]
    public void Loader_and_schema_both_reject(string at, string member, string? value, string path)
    {
        var json = Edit(at, member, value);

        Assert.False(SchemaAccepts(json));
        Assert.Equal(path, Assert.Throws<DatasetDefinitionException>(() => Datasets.Load(json)).Path);
    }

    [Theory]
    [InlineData("entities/0/reports/0/data/properties/noise", "min", "30", Properties + ".noise.min")]
    [InlineData("entities/0/reports/0/data/properties/level", "start", "101", Properties + ".level.start")]
    [InlineData("entities/0/reports/0/data/properties/count", "max", "0", Properties + ".count.max")]
    [InlineData("entities/0/reports/0/data/properties/samples", "minLength", "4", Properties + ".samples.minLength")]
    [InlineData("entities/0/reports/0/data/properties/noise", "id", "\"level\"", Properties + ".level.id")]
    [InlineData("scenarios/1/behaviors/0", "target", """{ "generatorId": "absent" }""", "$.scenarios[1].behaviors[0].target.generatorId")]
    [InlineData("scenarios/1/behaviors/2", "id", "\"hide\"", "$.scenarios[1].behaviors[2].id")]
    [InlineData("scenarios/1", "name", "\"normal\"", "$.scenarios[1].name")]
    public void Loader_rejects_cross_member_rules(string at, string member, string value, string path)
    {
        var exception = Assert.Throws<DatasetDefinitionException>(() => Datasets.Load(Edit(at, member, value)));

        Assert.Equal(path, exception.Path);
    }

    [Fact]
    public void Behaviors_out_of_application_order_fail_loading()
    {
        var document = Datasets.Node();
        var behaviors = document["scenarios"]![1]!["behaviors"]!.AsArray();
        var first = behaviors[0]!;
        behaviors.RemoveAt(0);
        behaviors.Add(first);

        var exception = Assert.Throws<DatasetDefinitionException>(() => Datasets.Load(document.ToJsonString()));

        Assert.Equal("$.scenarios[1].behaviors[2].type", exception.Path);
    }

    [Theory]
    [InlineData("{", "$")]
    [InlineData("[]", "$")]
    [InlineData("""{ "datasetRevision": "a", "datasetRevision": "b" }""", "$.datasetRevision")]
    public void Malformed_text_fails_with_a_path(string json, string path)
    {
        var exception = Assert.Throws<DatasetDefinitionException>(() => Datasets.Load(json));

        Assert.StartsWith(path, exception.Message, StringComparison.Ordinal);
    }

    private static string Edit(string at, string member, string? value)
    {
        var document = Datasets.Node();
        var node = document;
        foreach (var segment in at.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            node = int.TryParse(segment, out var index) ? node[index]! : node[segment]!;
        }

        if (value is null)
        {
            Assert.True(node.AsObject().Remove(member));
        }
        else
        {
            node[member] = JsonNode.Parse(value);
        }

        return document.ToJsonString();
    }
}
