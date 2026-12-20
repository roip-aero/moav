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
        { "uint64 on integer", "/level", LogicalValueType.UInt64, null },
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

    private static ProviderCatalog WithSignal(string path, LogicalValueType type, string? timestampPath, IReadOnlyList<string>? enumValues)
    {
        var c = TestFixture.LoadCatalog();
        using var schema = JsonDocument.Parse(Schema);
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
