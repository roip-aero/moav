using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Contracts.Catalog;
using Moav.Domain.Catalog;

namespace Moav.Application.Tests;

public class CatalogCompatibilityTests
{
    [Fact]
    public void Changing_an_optional_field_to_required_needs_a_new_schema_version()
    {
        var catalog = TestFixture.LoadCatalog();
        var schema = catalog.Schemas[0] with
        {
            Schema = JsonElement.Parse("""{"type":"object","properties":{"extra":{"type":"string"}}}"""),
        };
        catalog = catalog with { Schemas = [schema], Signals = [] };
        var previous = CatalogCompiler.Compile(catalog, "lab.adapter").Manifest;
        var reordered = schema with
        {
            Schema = JsonElement.Parse("""{ "properties":{"extra":{"type":"string"}}, "type":"object" }"""),
        };
        Assert.Empty(CatalogCompatibility.Check(previous, previous with { Schemas = [reordered] }));

        var changed = schema with
        {
            Schema = JsonElement.Parse("""{"type":"object","properties":{"extra":{"type":"string"}},"required":["extra"]}"""),
        };
        var candidate = catalog with { Schemas = [changed] };
        CatalogCompiler.Compile(candidate, "lab.adapter");
        var error = Assert.Throws<CatalogValidationException>(() =>
            CatalogCompiler.Compile(candidate, "lab.adapter", previous: previous));
        Assert.Contains(schema.SchemaId, error.Message, StringComparison.Ordinal);
        Assert.Empty(CatalogCompatibility.Check(previous, previous with { Schemas = [changed with { Version = changed.Version + 1 }] }));
    }

    [Fact]
    public void First_publication_and_display_or_path_changes_preserve_identity()
    {
        var previous = CatalogCompiler.Compile(TestFixture.LoadCatalog(), "lab.adapter").Manifest;
        var phase = previous.Signals.Single(s => s.Id == "a.phase");
        var candidate = previous with
        {
            Revision = "next",
            Signals = [phase with
            {
                DisplayName = "Mode",
                Description = "Synthetic mode",
                CategoryPath = ["Detail"],
                Tags = ["test"],
                ValuePath = "/details/mode",
                EnumValues = ["survey", "return", "idle"],
            }],
        };
        Assert.Empty(CatalogCompatibility.Check(null, candidate));
        Assert.Empty(CatalogCompatibility.Check(previous, candidate));
    }

    [Fact]
    public void Reused_signal_ids_cannot_change_meaning_or_owner()
    {
        var previous = CatalogCompiler.Compile(TestFixture.LoadCatalog(), "lab.adapter").Manifest;
        var phase = previous.Signals.Single(s => s.Id == "a.phase");
        SignalDescriptor[] incompatible =
        [
            phase with { Unit = "ticks" },
            phase with { ValueType = LogicalValueType.String, EnumValues = null },
            phase with { ProviderId = "lab.other" },
            phase with { ReportId = "lab.other" },
            phase with { EnumValues = ["idle", "Survey", "return"] },
            phase with { EnumValues = ["idle", "survey"] },
        ];
        foreach (var signal in incompatible)
        {
            var errors = CatalogCompatibility.Check(previous, previous with { Signals = [signal] });
            Assert.Contains(phase.Id, Assert.Single(errors), StringComparison.Ordinal);
            Assert.Empty(CatalogCompatibility.Check(previous, previous with { Signals = [signal with { Id = "lab.new" }] }));
        }
    }

    [Fact]
    public void Compiler_blocks_incompatible_publication_when_history_is_available()
    {
        var catalog = TestFixture.LoadCatalog();
        var previous = CatalogCompiler.Compile(catalog, "lab.adapter").Manifest;
        var candidate = catalog with { Signals = [catalog.Signals[0] with { Unit = "cycles" }] };
        Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(candidate, "lab.adapter", previous: previous));
    }
}
