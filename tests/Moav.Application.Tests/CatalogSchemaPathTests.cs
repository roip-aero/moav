using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Contracts.Catalog;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests;

/// <summary>Signal paths are resolved against the owning report schema at catalog load.</summary>
public class CatalogSchemaPathTests
{
    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "level": { "type": "integer" },
            "amount": { "type": "number" },
            "flag": { "type": "boolean" },
            "label": { "type": ["string", "null"] },
            "mode": { "type": "string", "enum": ["a", "b", "c"] },
            "pair": { "type": "array", "prefixItems": [{ "type": "number" }, { "type": "string" }], "items": false },
            "list": { "type": "array", "items": { "type": "number" } },
            "nested": { "$ref": "#/$defs/inner" },
            "either": { "anyOf": [{ "type": "object", "properties": { "a": { "type": "integer" } } }, { "type": "string" }] },
            "open": { "type": "object" },
            "bounded": { "type": "array", "items": { "type": "number" }, "maxItems": 2 },
            "stamps": { "type": "array", "items": { "type": "string" }, "maxItems": 3 },
            "holes": { "type": "array", "prefixItems": [{ "type": "number" }, false], "items": { "type": "number" } },
            "closed": { "type": "object", "additionalProperties": false, "properties": { "k": { "type": "string" } } }
          },
          "$defs": {
            "inner": { "type": "object", "additionalProperties": false, "properties": { "v": { "type": "integer" } } }
          }
        }
        """;

    public static TheoryData<string, string, LogicalValueType, string?> CompatiblePaths() => new()
    {
        { "int32 on integer", "/level", LogicalValueType.Int32, null },
        { "int64 on string", "/label", LogicalValueType.Int64, null },
        { "uint64 on string", "/label", LogicalValueType.UInt64, null },
        { "decimal on string", "/label", LogicalValueType.Decimal, null },
        { "index within maxItems", "/bounded/1", LogicalValueType.Float64, null },
        { "timestamp within maxItems", "/level", LogicalValueType.Int32, "/stamps/2" },
        { "index before a false prefix item", "/holes/0", LogicalValueType.Float64, null },
        { "float64 on number", "/amount", LogicalValueType.Float64, null },
        { "float64 on integer", "/level", LogicalValueType.Float64, null },
        { "string allowing null", "/label", LogicalValueType.String, null },
        { "enum subset of schema enum", "/mode", LogicalValueType.Enum, null },
        { "fixed prefix index", "/pair/1", LogicalValueType.String, null },
        { "items index", "/list/7", LogicalValueType.Float64, null },
        { "local $ref", "/nested/v", LogicalValueType.Int32, null },
        { "undecidable anyOf", "/either/a", LogicalValueType.Int32, null },
        { "open object", "/open/anything", LogicalValueType.String, null },
        { "array kind", "/list", LogicalValueType.Array, null },
        { "object kind", "/open", LogicalValueType.Object, null },
        { "timestamp string", "/level", LogicalValueType.Int32, "/label" },
    };

    public static TheoryData<string, string, LogicalValueType, string?, string> IncompatiblePaths() => new()
    {
        { "through a scalar", "/level/x", LogicalValueType.Int32, null, "cannot be resolved below it" },
        { "undeclared closed property", "/closed/z", LogicalValueType.String, null, "additionalProperties is false" },
        { "undeclared property behind $ref", "/nested/w", LogicalValueType.Int32, null, "additionalProperties is false" },
        { "prefix index out of range", "/pair/2", LogicalValueType.String, null, "outside the 2 fixed prefixItems" },
        { "every anyOf alternative fails", "/either/a/b", LogicalValueType.Int32, null, "cannot be resolved below it" },
        { "non-index into array", "/list/first", LogicalValueType.Float64, null, "not a fixed array index" },
        { "string on integer", "/level", LogicalValueType.String, null, "incompatible with logical type" },
        { "uint64 on integer", "/level", LogicalValueType.UInt64, null, "incompatible with logical type" },
        { "int64 on number", "/amount", LogicalValueType.Int64, null, "incompatible with logical type" },
        { "decimal on number", "/amount", LogicalValueType.Decimal, null, "incompatible with logical type" },
        { "index beyond maxItems", "/bounded/2", LogicalValueType.Float64, null, "exceeds maxItems 2" },
        { "timestamp beyond maxItems", "/level", LogicalValueType.Int32, "/stamps/3", "exceeds maxItems 3" },
        { "index after a false prefix item", "/holes/2", LogicalValueType.Float64, null, "prefixItems 1 is false" },
        { "timestamp after a false prefix item", "/level", LogicalValueType.Int32, "/holes/3", "prefixItems 1 is false" },
        { "timestamp beyond closed prefixItems", "/level", LogicalValueType.Int32, "/pair/5", "items is false" },
        { "int32 on number", "/amount", LogicalValueType.Int32, null, "incompatible with logical type" },
        { "boolean on string", "/label", LogicalValueType.Boolean, null, "incompatible with logical type" },
        { "float64 on boolean", "/flag", LogicalValueType.Float64, null, "incompatible with logical type" },
        { "prefix item type", "/pair/0", LogicalValueType.String, null, "incompatible with logical type" },
        { "enum not in schema enum", "/mode", LogicalValueType.Enum, null, "not allowed by the schema enum" },
        { "object kind on array", "/list", LogicalValueType.Object, null, "incompatible with logical type" },
        { "timestamp not a string", "/level", LogicalValueType.Int32, "/amount", "not a timestamp string" },
        { "timestamp undeclared", "/level", LogicalValueType.Int32, "/closed/t", "additionalProperties is false" },
    };

    [Theory]
    [MemberData(nameof(CompatiblePaths))]
    public void Compatible_paths_compile(string scenario, string path, LogicalValueType type, string? timestampPath)
    {
        var enumValues = type == LogicalValueType.Enum ? new[] { "a", "c" } : null;
        var compiled = CatalogCompiler.Compile(WithSignal(path, type, timestampPath, enumValues), "example.adapter");
        Assert.True(compiled.TryGetSignal(TestFixture.ProviderId, "a.probe", out _), scenario);
    }

    [Theory]
    [MemberData(nameof(IncompatiblePaths))]
    public void Incompatible_paths_are_rejected_before_readiness(string scenario, string path, LogicalValueType type, string? timestampPath, string expected)
    {
        var enumValues = type == LogicalValueType.Enum ? new[] { "a", "z" } : null;
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(WithSignal(path, type, timestampPath, enumValues), "example.adapter"));
        var error = Assert.Single(ex.Errors);
        Assert.Contains("a.probe", error, StringComparison.Ordinal);
        Assert.True(error.Contains(expected, StringComparison.Ordinal), $"{scenario}: {error}");
    }

    [Fact]
    public void Fixture_signals_are_checked_against_the_fixture_schema()
    {
        var c = TestFixture.LoadCatalog();
        var phase = c.Signals.Single(s => s.Id == "a.phase");
        var broken = c with { Signals = [.. c.Signals.Where(s => s.Id != "a.phase"), phase with { EnumValues = ["idle", "survey", "return", "landing"] }] };
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(broken, "example.adapter"));
        Assert.Contains(ex.Errors, e => e.Contains("landing", StringComparison.Ordinal));
    }

    [Fact]
    public void Self_referential_ref_is_rejected_as_too_complex()
    {
        const string loop = """{"type":"object","properties":{"self":{"$ref":"#/$defs/loop"}},"$defs":{"loop":{"$ref":"#/$defs/loop"}}}""";
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(WithSignal("/self", LogicalValueType.Int32, null, null, loop), "example.adapter"));
        Assert.Contains(ex.Errors, e => e.Contains(SchemaPathChecker.TooComplex, StringComparison.Ordinal) && e.Contains("refers back to itself", StringComparison.Ordinal));
    }

    [Fact]
    public void Ref_fan_out_bomb_is_rejected_as_too_complex()
    {
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(WithSignal("/bomb", LogicalValueType.Int32, null, null, Bomb(24)), "example.adapter"));
        Assert.Contains(ex.Errors, e => e.Contains(SchemaPathChecker.TooComplex, StringComparison.Ordinal));
    }

    [Fact]
    public void Path_resolution_has_its_own_budget_and_cycle_detection()
    {
        using var bomb = JsonDocument.Parse(Bomb(24));
        var level = TestFixture.LoadCatalog().Signals.Single(s => s.Id == "a.level");
        Assert.StartsWith(SchemaPathChecker.TooComplex, SchemaPathChecker.CheckValue(bomb.RootElement, Domain.Extraction.JsonPointer.Parse("/bomb"), level), StringComparison.Ordinal);

        using var loop = JsonDocument.Parse("""{"properties":{"self":{"$ref":"#/$defs/loop"}},"$defs":{"loop":{"allOf":[{"$ref":"#/$defs/loop"}]}}}""");
        Assert.StartsWith(SchemaPathChecker.TooComplex, SchemaPathChecker.CheckTimestamp(loop.RootElement, Domain.Extraction.JsonPointer.Parse("/self")), StringComparison.Ordinal);
    }

    [Fact]
    public void Recursive_schema_that_consumes_the_path_is_accepted()
    {
        const string tree = """{"type":"object","properties":{"v":{"type":"integer"},"child":{"$ref":"#"}}}""";
        var compiled = CatalogCompiler.Compile(WithSignal("/child/child/v", LogicalValueType.Int32, null, null, tree), "example.adapter");
        Assert.True(compiled.TryGetSignal(TestFixture.ProviderId, "a.probe", out _));
    }

    /// <summary>Each level applies the next level twice at the same location: 2^depth applications.</summary>
    private static string Bomb(int depth)
    {
        var defs = Enumerable.Range(0, depth).Select(i =>
            "\"a" + i + "\":{\"allOf\":[{\"$ref\":\"#/$defs/a" + (i + 1) + "\"},{\"$ref\":\"#/$defs/a" + (i + 1) + "\"}]}");
        return "{\"type\":\"object\",\"properties\":{\"bomb\":{\"$ref\":\"#/$defs/a0\"}},\"$defs\":{" +
            string.Join(",", defs) + ",\"a" + depth + "\":{\"type\":\"integer\"}}}";
    }

    private static ProviderCatalog WithSignal(string path, LogicalValueType type, string? timestampPath, IReadOnlyList<string>? enumValues, string schemaText = Schema)
    {
        var c = TestFixture.LoadCatalog();
        using var schema = JsonDocument.Parse(schemaText);
        var template = c.Signals[0];
        var probe = template with
        {
            Id = "a.probe",
            ValuePath = path,
            ValueType = type,
            TimestampPath = timestampPath,
            EnumValues = enumValues,
            ExpectedRange = null,
        };
        return c with { Signals = [probe], Schemas = [c.Schemas[0] with { Schema = schema.RootElement }] };
    }
}
