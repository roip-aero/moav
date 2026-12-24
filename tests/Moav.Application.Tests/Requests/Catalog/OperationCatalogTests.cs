using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Contracts.Catalog;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests.Requests.Catalog;

public sealed class OperationCatalogTests
{
    private const string Source = "demo.uav-a";

    private static ProviderCatalog Load() => JsonSerializer.Deserialize<ProviderCatalog>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", "operations-catalog.json")),
        MoavJson.Options)!;

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static OperationPlan Plan(CompiledCatalog compiled, string id)
    {
        Assert.True(compiled.TryGetOperation(Source, id, out var plan));
        return plan;
    }

    [Fact]
    public void Operation_catalog_compiles_with_validators_prepared_once()
    {
        var compiled = CatalogCompiler.Compile(Load(), "example.adapter");

        Assert.Equal(5, compiled.Manifest.Operations!.Count);
        var sample = Plan(compiled, "a.generate-sample");
        Assert.Null(sample.ValidateInput(Json("""{"count":5}""")));
        Assert.NotNull(sample.ValidateInput(Json("""{"count":0}""")));
        Assert.NotNull(sample.ValidateInput(default));
        Assert.Null(sample.ValidateOutput(Json("""{"samples":[1]}""")));

        // Operations sharing a schema share one prepared validator.
        Assert.Same(Plan(compiled, "a.fail").Input, Plan(compiled, "a.invalid-output").Input);
        Assert.Same(sample.Input, Plan(compiled, "a.generate-sample").Input);
        Assert.False(compiled.TryGetOperation("other.source", "a.fail", out _));
    }

    [Fact]
    public void Concurrency_defaults_to_one_per_operation_and_groups_share_a_key()
    {
        var compiled = CatalogCompiler.Compile(Load(), "example.adapter");

        Assert.Equal(1, Plan(compiled, "a.generate-sample").ConcurrencyLimit);
        Assert.NotEqual(Plan(compiled, "a.generate-sample").ConcurrencyKey, Plan(compiled, "a.acknowledge").ConcurrencyKey);
        Assert.Equal(Plan(compiled, "a.run-steps").ConcurrencyKey, Plan(compiled, "a.fail").ConcurrencyKey);
    }

    [Fact]
    public void Fingerprint_is_stable_and_follows_the_definition()
    {
        var first = Plan(CatalogCompiler.Compile(Load(), "example.adapter"), "a.fail").Fingerprint;
        var again = Plan(CatalogCompiler.Compile(Load(), "example.adapter"), "a.fail").Fingerprint;
        var changed = Plan(CatalogCompiler.Compile(Change("a.fail", o => o with { Version = 2 }), "example.adapter"), "a.fail").Fingerprint;

        Assert.Equal(first, again);
        Assert.NotEqual(first, changed);
    }

    [Fact]
    public void Targets_are_checked_against_policy_and_entity_type()
    {
        var compiled = CatalogCompiler.Compile(Load(), "example.adapter");
        var required = Plan(compiled, "a.generate-sample");
        var optional = Plan(compiled, "a.run-steps");
        var none = Plan(compiled, "a.fail");

        Assert.Null(compiled.CheckOperationTarget(required, "unit-a"));
        Assert.NotNull(compiled.CheckOperationTarget(required, null));
        Assert.NotNull(compiled.CheckOperationTarget(required, "unit-z"));
        Assert.Null(compiled.CheckOperationTarget(optional, null));
        Assert.Null(compiled.CheckOperationTarget(optional, "unit-a2"));
        Assert.Null(compiled.CheckOperationTarget(none, null));
        Assert.NotNull(compiled.CheckOperationTarget(none, "unit-a"));
    }

    [Fact]
    public void A_null_output_requires_an_explicit_declaration()
    {
        var nullValue = Json("null");
        Assert.Null(Plan(CatalogCompiler.Compile(Load(), "example.adapter"), "a.acknowledge").ValidateOutput(nullValue));
        Assert.NotNull(Plan(CatalogCompiler.Compile(Load(), "example.adapter"), "a.generate-sample").ValidateOutput(nullValue));

        Assert.Null(Output("""{"type":["object","null"]}""").ValidateOutput(nullValue));
        Assert.Null(Output("""{"anyOf":[{"$ref":"#/$defs/none"},{"type":"object"}],"$defs":{"none":{"type":"null"}}}""").ValidateOutput(nullValue));
        Assert.Null(Output("""{"const":null}""").ValidateOutput(nullValue));

        // An unconstrained schema accepts null to the validator, but never declared it.
        var open = Output("{}");
        Assert.NotNull(open.ValidateOutput(nullValue));
        Assert.Null(open.ValidateOutput(Json("{}")));
        Assert.NotNull(open.ValidateOutput(default));

        // Naming null does not override the rest of the schema.
        Assert.NotNull(Output("""{"type":"object","anyOf":[{"type":"null"},{"type":"object"}]}""").ValidateOutput(nullValue));
    }

    [Fact]
    public void Report_validation_is_not_weakened()
    {
        var compiled = CatalogCompiler.Compile(Load(), "example.adapter");

        Assert.True(compiled.TryGetReport(Source, "a.overview", out var report));
        Assert.NotNull(report.Schema.Validate(Json("null")));
        Assert.NotNull(report.Schema.Validate(Json("{}")));
    }

    [Fact]
    public void Operation_free_catalogs_publish_no_operations()
    {
        var compiled = CatalogCompiler.Compile(TestFixture.LoadCatalog(), "example.adapter");

        Assert.Null(compiled.Manifest.Operations);
        Assert.False(compiled.TryGetOperation(Source, "a.fail", out _));
    }

    public static TheoryData<string, string> BrokenOperations() => new()
    {
        { "duplicate-operation", "declared more than once" },
        { "collides-with-signal", "declared more than once" },
        { "malformed-id", "malformed" },
        { "unknown-origin", "undeclared source" },
        { "zero-version", "positive version" },
        { "blank-description", "description" },
        { "repeated-capability", "capability" },
        { "missing-input", "missing input schema" },
        { "missing-output-version", "missing output schema" },
        { "no-schema-reference", "missing input schema" },
        { "zero-minimum", "invalid timeout range" },
        { "default-below-minimum", "invalid timeout range" },
        { "maximum-below-default", "invalid timeout range" },
        { "maximum-above-ceiling", "invalid timeout range" },
        { "no-timeout", "invalid timeout range" },
        { "no-target", "unsupported target" },
        { "unknown-requirement", "unsupported target" },
        { "types-without-target", "unsupported target" },
        { "unknown-entity-type", "unsupported target" },
        { "repeated-entity-type", "unsupported target" },
        { "zero-limit", "concurrency limit" },
        { "large-limit", "concurrency limit" },
        { "malformed-group", "malformed" },
        { "unequal-group-limits", "different limit" },
        { "null-operation", "null operation" },
    };

    [Theory]
    [MemberData(nameof(BrokenOperations))]
    public void Invalid_operations_are_rejected_before_readiness(string breakage, string expected)
    {
        var error = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(Break(breakage), "example.adapter"));

        Assert.Contains(error.Errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    private static ProviderCatalog Break(string breakage) => breakage switch
    {
        "duplicate-operation" => Add(o => o),
        "collides-with-signal" => Change("a.fail", o => o with { Id = "a.level" }),
        "malformed-id" => Change("a.fail", o => o with { Id = "Fail" }),
        "unknown-origin" => Change("a.fail", o => o with { ProviderId = "other.source" }),
        "zero-version" => Change("a.fail", o => o with { Version = 0 }),
        "blank-description" => Change("a.fail", o => o with { Description = " " }),
        "repeated-capability" => Change("a.fail", o => o with { Capabilities = ["x", "x"] }),
        "missing-input" => Change("a.fail", o => o with { InputSchema = new("a.absent", 1) }),
        "missing-output-version" => Change("a.fail", o => o with { OutputSchema = new("a.empty", 2) }),
        "no-schema-reference" => Change("a.fail", o => o with { InputSchema = null! }),
        "zero-minimum" => Change("a.fail", o => o with { Timeout = new(0, 10, 20) }),
        "default-below-minimum" => Change("a.fail", o => o with { Timeout = new(10, 9, 20) }),
        "maximum-below-default" => Change("a.fail", o => o with { Timeout = new(1, 10, 9) }),
        "maximum-above-ceiling" => Change("a.fail", o => o with { Timeout = new(1, 10, 120_001) }),
        "no-timeout" => Change("a.fail", o => o with { Timeout = null! }),
        "no-target" => Change("a.fail", o => o with { Target = null! }),
        "unknown-requirement" => Change("a.fail", o => o with { Target = new((OperationTargetRequirement)9, []) }),
        "types-without-target" => Change("a.fail", o => o with { Target = new(OperationTargetRequirement.None, ["fictional-vehicle"]) }),
        "unknown-entity-type" => Change("a.fail", o => o with { Target = new(OperationTargetRequirement.Required, ["fictional-boat"]) }),
        "repeated-entity-type" => Change("a.fail", o => o with
        {
            Target = new(OperationTargetRequirement.Optional, ["fictional-vehicle", "fictional-vehicle"]),
        }),
        "zero-limit" => Change("a.acknowledge", o => o with { Concurrency = new(0) }),
        "large-limit" => Change("a.acknowledge", o => o with { Concurrency = new(5) }),
        "malformed-group" => Change("a.acknowledge", o => o with { Concurrency = new(1, "Bad Group") }),
        "unequal-group-limits" => Change("a.fail", o => o with { Concurrency = new(2, "bench") }),
        "null-operation" => Load() with { Operations = [null!] },
        _ => throw new ArgumentOutOfRangeException(nameof(breakage), breakage, null),
    };

    private static ProviderCatalog Change(string id, Func<OperationDescriptor, OperationDescriptor> change)
    {
        var catalog = Load();
        return catalog with { Operations = [.. catalog.Operations!.Select(o => o.Id == id ? change(o) : o)] };
    }

    private static ProviderCatalog Add(Func<OperationDescriptor, OperationDescriptor> change)
    {
        var catalog = Load();
        return catalog with { Operations = [.. catalog.Operations!, change(catalog.Operations![0])] };
    }

    private static OperationPlan Output(string schema)
    {
        var catalog = Change("a.acknowledge", o => o with { OutputSchema = new("a.probe", 1) });
        catalog = catalog with { Schemas = [.. catalog.Schemas, new SchemaDescriptor("a.probe", 1, Json(schema))] };
        return Plan(CatalogCompiler.Compile(catalog, "example.adapter"), "a.acknowledge");
    }
}
