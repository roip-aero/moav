using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Contracts.Catalog;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests;

/// <summary>Signal paths are resolved against the owning report schema at catalog load.</summary>
public class CatalogSchemaPathTests
{
    [Theory]
    [InlineData("""{"properties":{"v":{"type":"array","prefixItems":[{"$ref":"#/$defs/open","allOf":[false]}]}},"$defs":{"open":true}}""", "unreachable")]
    [InlineData("""{"properties":{"v":{"$ref":"#/$defs/missing"}}}""", "unresolved")]
    [InlineData("""{"$defs":{"unused":{"$ref":"file:///invented.json"}}}""", "non-local")]
    [InlineData("""{"properties":{"v":{"unevaluatedItems":false}}}""", "unsupported keyword")]
    [InlineData("""{"properties":{"v":{"maxLengthHint":4}}}""", "unsupported keyword")]
    [InlineData("""{"additionalItems":false}""", "unsupported keyword")]
    [InlineData("""{"$schema":"https://example.invalid/dialect"}""", "unsupported dialect")]
    [InlineData("""{"properties":{"v":{"type":"array","maxItems":2.0}}}""", "exceeds maxItems")]
    [InlineData("""{"properties":{"v":{"type":"array","prefixItems":[{"$ref":"#/$defs/end"}]}},"$defs":{"end":false}}""", "unreachable")]
    [InlineData("""{"properties":{"v":{"$ref":"https://example.invalid/schema","$ref":"#/$defs/v"}},"$defs":{"v":true}}""", "duplicate")]
    public void Unsupported_or_impossible_schemas_fail_before_publication(string schema, string reason)
    {
        var candidate = WithSignal("/v/2", LogicalValueType.Int32, null, null, schema);
        var error = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(candidate, "lab.adapter"));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Local_reference_can_address_a_literal_asterisk()
    {
        const string schema = """{"properties":{"v":{"$ref":"#/$defs/*"}},"$defs":{"*":{"type":"integer"}}}""";
        var candidate = WithSignal("/v", LogicalValueType.Int32, null, null, schema);
        var compiled = CatalogCompiler.Compile(candidate, "lab.adapter");
        Assert.True(compiled.TryGetSignal(TestFixture.ProviderId, "a.probe", out _));
    }

    [Fact]
    public void Timestamp_must_allow_a_utc_value()
    {
        const string schema = """{"properties":{"time":{"const":"never"}}}""";
        var candidate = WithSignal("/v", LogicalValueType.Int32, "/time", null, schema);
        var error = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(candidate, "lab.adapter"));
        Assert.Contains("timestampPath", error.Message, StringComparison.Ordinal);
    }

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
            "closed": { "type": "object", "additionalProperties": false, "properties": { "k": { "type": "string" } } },
            "sensors": { "type": "object", "patternProperties": { "^sensor_": { "type": "number" }, "_at$": { "type": "string" } }, "additionalProperties": false },
            "tagged": { "type": "object", "properties": { "n_fixed": { "type": "number" } }, "patternProperties": { "^n_": { "type": "number" } }, "additionalProperties": { "type": "string" } },
            "overlap": { "type": "object", "properties": { "n_mixed": { "type": ["number", "string"] } }, "patternProperties": { "^n_": { "type": "string" } } }
          },
          "$defs": {
            "inner": { "type": "object", "additionalProperties": false, "properties": { "v": { "type": "integer" } } }
          }
        }
        """;

    public static TheoryData<string, string, LogicalValueType, string?> CompatiblePaths() => new()
    {
        { "int32 on integer", "/level", LogicalValueType.Int32, null },
        { "patternProperties match", "/sensors/sensor_1", LogicalValueType.Float64, null },
        { "patternProperties match is unanchored", "/sensors/sensor_9", LogicalValueType.Float64, "/sensors/start_at" },
        { "unmatched name falls to additionalProperties schema", "/tagged/other", LogicalValueType.String, "/tagged/zone" },
        { "pattern applies alongside a declared property", "/tagged/n_fixed", LogicalValueType.Float64, null },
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
        { "name matching no pattern, additionalProperties false", "/sensors/missing", LogicalValueType.Float64, null, "matches no patternProperties pattern and additionalProperties is false" },
        { "timestamp matching no pattern, additionalProperties false", "/level", LogicalValueType.Int32, "/sensors/missing", "matches no patternProperties pattern and additionalProperties is false" },
        { "pattern schema type is checked", "/sensors/sensor_1", LogicalValueType.String, null, "incompatible with logical type" },
        { "timestamp on a numeric pattern", "/level", LogicalValueType.Int32, "/sensors/sensor_2", "not a timestamp string" },
        { "unmatched name uses the additionalProperties schema", "/tagged/other", LogicalValueType.Float64, null, "incompatible with logical type" },
        { "timestamp on a matched numeric pattern", "/level", LogicalValueType.Int32, "/tagged/n_1", "not a timestamp string" },
        { "matching pattern constrains a declared property", "/overlap/n_mixed", LogicalValueType.Float64, null, "incompatible with logical type" },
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

    [Theory]
    [InlineData(double.NaN, null)]
    [InlineData(double.PositiveInfinity, null)]
    [InlineData(double.NegativeInfinity, null)]
    [InlineData(null, double.NaN)]
    [InlineData(null, double.PositiveInfinity)]
    [InlineData(null, double.NegativeInfinity)]
    public void Expected_range_bounds_must_be_finite(double? minimum, double? maximum)
    {
        var catalog = WithSignal("/amount", LogicalValueType.Float64, null, null);
        var probe = catalog.Signals[0] with { ExpectedRange = new ExpectedRange(minimum, maximum) };
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(catalog with { Signals = [probe] }, "example.adapter"));
        Assert.Contains(ex.Errors, e => e.Contains("expectedRange", StringComparison.Ordinal));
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

    [Theory]
    [InlineData("""{"type":"object","properties":{"child":{"allOf":[{"$ref":"#"},{"$ref":"#"}]},"v":{"type":"integer"}}}""", "/v")]
    [InlineData("""{"type":"object","properties":{"v":{"type":"integer"},"child":{"$ref":"#/$defs/node"}},"$defs":{"node":{"anyOf":[{"$ref":"#"},{"$ref":"#/$defs/alias"}]},"alias":{"$ref":"#"}}}""", "/v")]
    [InlineData("""{"type":"object","properties":{"v":{"type":"integer"},"child":{"$ref":"#"}},"allOf":[{"$ref":"#/$defs/again"}],"$defs":{"again":{"properties":{"child":{"$ref":"#"}}}}}""", "/v")]
    [InlineData("""{"type":"array","prefixItems":[{"type":"integer"}],"items":{"$ref":"#"},"contains":{"$ref":"#"}}""", "/0")]
    [InlineData("""{"allOf":[{"properties":{"child":{"$ref":"#"}}},{"additionalProperties":{"$ref":"#"}}]}""", "/v")]
    [InlineData("""{"anyOf":[{"patternProperties":{"^child":{"$ref":"#"}}},{"additionalProperties":{"$ref":"#"}}]}""", "/v")]
    [InlineData("""{"oneOf":[{"properties":{"child":{"$ref":"#"}}},{"patternProperties":{"^child":{"$ref":"#"}}}]}""", "/v")]
    [InlineData("""{"allOf":[{"prefixItems":[{"$ref":"#"}]},{"items":{"$ref":"#"}}]}""", "/0")]
    public void Recursive_fan_out_is_rejected_as_too_complex(string schema, string path)
    {
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(WithSignal(path, LogicalValueType.Int32, null, null, schema), "example.adapter"));
        Assert.Contains(ex.Errors, e => e.Contains(SchemaPathChecker.TooComplex, StringComparison.Ordinal) && e.Contains("recursive fan-out", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"v":{"type":"integer"},"left":{"$ref":"#"},"right":{"$ref":"#"}}}""", "/left/right/v")]
    [InlineData("""{"type":"object","properties":{"v":{"type":"integer"},"kids":{"type":"array","items":{"$ref":"#"}}},"allOf":[{"required":["v"]}]}""", "/kids/3/v")]
    [InlineData("""{"type":"object","properties":{"v":{"type":"integer"},"child":{"allOf":[{"$ref":"#"},{"required":["v"]}]}}}""", "/child/child/v")]
    public void Plain_structural_recursion_is_accepted(string schema, string path)
    {
        var compiled = CatalogCompiler.Compile(WithSignal(path, LogicalValueType.Int32, null, null, schema), "example.adapter");
        Assert.True(compiled.TryGetSignal(TestFixture.ProviderId, "a.probe", out _));
    }

    [Theory]
    [InlineData("(unbalanced")]
    [InlineData("[z-a]")]
    public void Unsupported_patterns_are_rejected(string pattern)
    {
        var schema = "{\"type\":\"object\",\"properties\":{\"v\":{\"type\":\"integer\"}},\"patternProperties\":{" + JsonSerializer.Serialize(pattern) + ":{\"type\":\"string\"}}}";
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(WithSignal("/v", LogicalValueType.Int32, null, null, schema), "example.adapter"));
        Assert.Contains(ex.Errors, e => e.Contains("is not supported", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"properties":{"v":{"$ref":"#inner"}},"$defs":{"target":{"$anchor":"inner","type":"string"}}}""")]
    [InlineData("""{"$anchor":"loop","$ref":"#loop"}""")]
    public void Named_references_cannot_hide_incompatible_types_or_cycles(string schema)
    {
        var catalog = WithSignal("/v", LogicalValueType.Int32, null, null, schema);
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(catalog, "example.adapter"));
        Assert.Contains(ex.Errors, e => e.Contains("unsupported $ref", StringComparison.Ordinal));
    }

    [Fact]
    public void Self_referential_ref_is_rejected_as_too_complex()
    {
        const string loop = """{"type":"object","properties":{"self":{"$ref":"#/$defs/loop"}},"$defs":{"loop":{"$ref":"#/$defs/loop"}}}""";
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(WithSignal("/self", LogicalValueType.Int32, null, null, loop), "example.adapter"));
        Assert.Contains(ex.Errors, e => e.Contains(SchemaPathChecker.TooComplex, StringComparison.Ordinal) && e.Contains("refers back to itself", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"const":"cold"}""", "/v")]
    [InlineData("""{"enum":[false,"cold"]}""", "/v")]
    [InlineData("""{"enum":[1,2]}""", "/v/child")]
    [InlineData("""{"const":{"child":false}}""", "/v/child")]
    public void Finite_constraints_rule_out_impossible_integer_paths(string constraint, string path)
    {
        var schema = """{"type":"object","properties":{"v":""" + constraint + "}}";
        var catalog = WithSignal(path, LogicalValueType.Int32, null, null, schema);
        var error = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(catalog, "example.adapter"));
        Assert.Contains(error.Errors, e => e.Contains("a.probe", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"enum":["cold"]}""")]
    [InlineData("""{"const":"cold"}""")]
    public void Enum_members_can_span_anyOf_branches(string first)
    {
        var schema = """{"properties":{"v":{"anyOf":[""" + first + """,{"enum":["warm"]}]}}}""";
        var catalog = WithSignal("/v", LogicalValueType.Enum, null, ["cold", "warm"], schema);
        CatalogCompiler.Compile(catalog, "example.adapter");
        var invalid = WithSignal("/v", LogicalValueType.Enum, null, ["cold", "hot"], schema);
        Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(invalid, "example.adapter"));
    }

    [Fact]
    public void Acyclic_fan_out_across_child_properties_exceeds_the_schema_budget()
    {
        var schema = Bomb(16).Replace("{\"allOf\":", "{\"properties\":{\"child\":{\"allOf\":", StringComparison.Ordinal)
            .Replace("]}", "]}}}", StringComparison.Ordinal);
        using var document = JsonDocument.Parse(schema);
        Assert.StartsWith(SchemaPathChecker.TooComplex, SchemaComplexity.Check(document.RootElement), StringComparison.Ordinal);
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

    [Theory]
    [InlineData(6, 5, false, "maximum payload depth")]
    [InlineData(4000, 32, true, "maximum payload depth")]
    [InlineData(4000, 5000, false, "traversal depth")]
    public void Recursive_pointer_depth_is_bounded(int length, int limit, bool timestamp, string reason)
    {
        const string tree = """{"properties":{"child":{"$ref":"#"}}}""";
        var path = string.Concat(Enumerable.Repeat("/child", length));
        var catalog = WithSignal(timestamp ? "/v" : path, LogicalValueType.Int32, timestamp ? path : null, null, tree);
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(catalog, "example.adapter", limit));
        Assert.Contains(ex.Errors, e => e.Contains(reason, StringComparison.Ordinal));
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
