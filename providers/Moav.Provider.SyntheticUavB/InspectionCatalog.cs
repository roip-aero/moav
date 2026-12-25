using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Moav.Contracts.Catalog;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavB;

/// <summary>The programmatic catalog of source B, and the checks applied to a replacement catalog file.</summary>
internal static class InspectionCatalog
{
    public const string ProviderId = "demo.uav-b";
    public const string ReportId = "b.inspection";

    private const string Revision = "demo-b-r1";
    private const int IntervalMs = 1000;
    private const int StaleAfterMs = 5000;

    private static readonly string[] Verdicts = ["hold", "recheck", "pass"];

    private static readonly JsonSerializerOptions Strict =
        new(MoavJson.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static ProviderCatalog Build()
    {
        var operations = SimulationOperations.All;
        return new ProviderCatalog(
            Revision,
            [new SourceDescriptor(ProviderId, "Synthetic UAV B", Revision,
                ["entities", "sourceTime", "sourceSession", "observationIdentity", "operations"])],
            [new EntityDescriptor(ProviderId, "unit-b", "Unit B", "fictional-vehicle")],
            [new ReportDescriptor(ProviderId, ReportId, "Inspection", ReportId, 1, true, IntervalMs, ["Inspection"], ["sample"],
                "Invented review of a fictional unit.")],
            [
                Signal("b.review-score", "/summary/score", LogicalValueType.Int32, "Review score", "count",
                    range: new ExpectedRange(0, 100), tags: ["sample", "comparable"]),
                Signal("b.review-verdict", "/summary/verdict", LogicalValueType.Enum, "Review verdict", values: Verdicts),
                Signal("b.review-note", "/summary/note", LogicalValueType.String, "Review note"),
                Signal("b.review-labels", "/labels", LogicalValueType.Array, "Review labels"),
                Signal("b.review-samples", "/samples", LogicalValueType.Array, "Recent scores"),
            ],
            [new SchemaDescriptor(ReportId, 1, ReportSchema()), .. SimulationOperations.Schemas()],
            operations);
    }

    /// <summary>Reads a replacement catalog strictly and refuses one the generator or the controls cannot serve.</summary>
    public static ProviderCatalog Load(string path)
    {
        using var stream = File.OpenRead(path);
        var catalog = JsonSerializer.Deserialize<ProviderCatalog>(stream, Strict) ?? throw Invalid("the file is empty");
        if (catalog.Sources.Count != 1 || catalog.Sources[0].ProviderId != ProviderId)
        {
            throw Invalid($"exactly one source '{ProviderId}' is required");
        }

        var report = catalog.Reports.SingleOrDefault(r => r.ProviderId == ProviderId && r.Id == ReportId);
        if (report is not { EntityScoped: true })
        {
            throw Invalid($"an entity-scoped report '{ReportId}' is required");
        }

        if (!catalog.Schemas.Any(s => s.SchemaId == report.SchemaId && s.Version == report.SchemaVersion))
        {
            throw Invalid($"schema '{report.SchemaId}' version {report.SchemaVersion} is required");
        }

        if (!catalog.Entities.Any(e => e.ProviderId == ProviderId))
        {
            throw Invalid("at least one entity is required");
        }

        var refused = catalog.Operations?.FirstOrDefault(o => !SimulationOperations.IsAllowed(o.Id, o.Version));
        return refused is null
            ? catalog
            : throw Invalid($"operation '{refused.Id}' version {refused.Version} is not an allowlisted operation");
    }

    private static InvalidOperationException Invalid(string reason) => new($"Synthetic UAV B catalog is not usable: {reason}.");

    private static SignalDescriptor Signal(
        string id, string path, LogicalValueType type, string name, string? unit = null, string[]? values = null,
        ExpectedRange? range = null, string[]? tags = null) =>
        new(ProviderId, id, ReportId, path, type, name, unit, null, values, range, IntervalMs, StaleAfterMs,
            ["Inspection"], tags ?? ["sample"]);

    private static JsonElement ReportSchema() => Schemas.Object(
        ["summary", "labels", "samples"],
        ("summary", Schemas.Nested(
            ["score", "verdict"],
            ("score", new JsonObject
            {
                ["type"] = new JsonArray("integer", "null"),
                ["minimum"] = int.MinValue,
                ["maximum"] = int.MaxValue,
            }),
            ("verdict", Schemas.Choice(Verdicts)),
            // Optional and nullable: absent and explicit null are different observations.
            ("note", new JsonObject { ["type"] = new JsonArray("string", "null") }))),
        ("labels", Schemas.Array(new JsonObject { ["type"] = "string" }, 4)),
        ("samples", Schemas.Array(new JsonObject { ["type"] = "integer" }, InspectionEventGenerator.SampleWindow)));
}

/// <summary>Small builders for the closed JSON Schema subset used by the catalog.</summary>
internal static class Schemas
{
    public static JsonElement Object(string[] required, params (string Name, JsonObject Schema)[] properties)
    {
        var schema = Nested(required, properties);
        schema["$schema"] = "https://json-schema.org/draft/2020-12/schema";
        return JsonSerializer.SerializeToElement(schema);
    }

    public static JsonObject Nested(string[] required, params (string Name, JsonObject Schema)[] properties)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = new JsonObject(properties.Select(p => KeyValuePair.Create(p.Name, (JsonNode?)p.Schema))),
        };
        if (required.Length > 0)
        {
            schema["required"] = new JsonArray([.. required.Select(name => (JsonNode)name)]);
        }

        return schema;
    }

    public static JsonObject Array(JsonObject items, int maximum) =>
        new() { ["type"] = "array", ["maxItems"] = maximum, ["items"] = items };

    public static JsonObject Choice(IEnumerable<string> values) =>
        new() { ["type"] = "string", ["enum"] = new JsonArray([.. values.Select(value => (JsonNode)value)]) };

    public static JsonObject Integer(long minimum, long maximum) =>
        new() { ["type"] = "integer", ["minimum"] = minimum, ["maximum"] = maximum };
}
