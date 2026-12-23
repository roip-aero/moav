using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests;

public class CatalogCompilerTests
{
    [Fact]
    public void Fixture_catalog_compiles_with_prepared_plans()
    {
        var compiled = CatalogCompiler.Compile(TestFixture.LoadCatalog(), "example.adapter");
        Assert.Equal("demo-a-r1", compiled.Revision);
        Assert.Equal("example.adapter", compiled.Manifest.AdapterInstanceId);
        Assert.True(compiled.TryGetReport(TestFixture.ProviderId, "a.overview", out var plan));
        Assert.Equal(4, plan.Signals.Count);
        Assert.True(compiled.HasEntity(TestFixture.ProviderId, "unit-a2"));
        Assert.Null(compiled.CheckSignalStream(new StreamKey(TestFixture.ProviderId, "unit-a", "a.level")));
    }

    [Fact]
    public void Stream_checks_explain_unknown_and_ambiguous_targets()
    {
        var compiled = CatalogCompiler.Compile(TestFixture.LoadCatalog(), "example.adapter");
        Assert.Equal("UNKNOWN_STREAM", compiled.CheckSignalStream(new StreamKey(TestFixture.ProviderId, "unit-a", "a.missing"))!.Value.Code);
        Assert.Equal("UNKNOWN_STREAM", compiled.CheckSignalStream(new StreamKey(TestFixture.ProviderId, "unit-z", "a.level"))!.Value.Code);
        Assert.Equal("UNKNOWN_STREAM", compiled.CheckSignalStream(new StreamKey("other.source", "unit-a", "a.level"))!.Value.Code);
        Assert.Equal("AMBIGUOUS_TARGET", compiled.CheckSignalStream(new StreamKey(TestFixture.ProviderId, null, "a.level"))!.Value.Code);
        Assert.Equal("INVALID_IDENTIFIER", compiled.CheckSignalStream(new StreamKey(TestFixture.ProviderId, "Unit-A", "a.level"))!.Value.Code);
    }

    public static TheoryData<string, string> BrokenCatalogs() => new()
    {
        { "duplicate-signal", "declared more than once" },
        { "blank-revision", "revision" },
        { "signal-report-collision", "declared more than once" },
        { "dangling-report", "missing report" },
        { "missing-schema", "missing schema" },
        { "bad-pointer", "invalid valuePath" },
        { "empty-pointer", "invalid valuePath" },
        { "enum-without-values", "declares no enumValues" },
        { "malformed-id", "malformed" },
        { "undeclared-source", "undeclared source" },
        { "duplicate-entity", "declared more than once" },
        { "remote-ref", "non-local $ref" },
        { "no-sources", "no source" },
    };

    [Theory]
    [MemberData(nameof(BrokenCatalogs))]
    public void Invalid_catalogs_are_rejected_before_readiness(string breakage, string expectedMessage)
    {
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(Break(TestFixture.LoadCatalog(), breakage), "example.adapter"));
        Assert.Contains(ex.Errors, e => e.Contains(expectedMessage, StringComparison.Ordinal));
    }

    [Fact]
    public void All_problems_are_reported_together()
    {
        var catalog = Break(Break(TestFixture.LoadCatalog(), "dangling-report"), "malformed-id");
        var ex = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(catalog, "example.adapter"));
        Assert.True(ex.Errors.Count >= 2);
    }

    private static ProviderCatalog Break(ProviderCatalog c, string breakage)
    {
        var level = c.Signals.Single(s => s.Id == "a.level");
        return breakage switch
        {
            "blank-revision" => c with { Sources = [c.Sources[0] with { Revision = " " }] },
            "duplicate-signal" => c with { Signals = [.. c.Signals, level] },
            "signal-report-collision" => c with { Signals = [.. c.Signals, level with { Id = "a.overview" }] },
            "dangling-report" => c with { Signals = [.. c.Signals, level with { Id = "a.orphan", ReportId = "a.nothing" }] },
            "missing-schema" => c with { Reports = [c.Reports[0] with { SchemaVersion = 9 }] },
            "bad-pointer" => c with { Signals = [.. c.Signals, level with { Id = "a.bad", ValuePath = "sampleLevel" }] },
            "empty-pointer" => c with { Signals = [.. c.Signals, level with { Id = "a.bad", ValuePath = "" }] },
            "enum-without-values" => c with { Signals = [.. c.Signals.Where(s => s.Id != "a.phase"), c.Signals.Single(s => s.Id == "a.phase") with { EnumValues = null }] },
            "malformed-id" => c with { Signals = [.. c.Signals, level with { Id = "A.Level2" }] },
            "undeclared-source" => c with { Entities = [.. c.Entities, new EntityDescriptor("other.source", "unit-x", "X")] },
            "duplicate-entity" => c with { Entities = [.. c.Entities, c.Entities[0]] },
            "remote-ref" => c with { Schemas = [c.Schemas[0] with { Schema = JsonDocument.Parse("""{"$ref":"https://example.invalid/schema.json"}""").RootElement.Clone() }] },
            "no-sources" => c with { Sources = [] },
            _ => throw new ArgumentOutOfRangeException(nameof(breakage)),
        };
    }
}
