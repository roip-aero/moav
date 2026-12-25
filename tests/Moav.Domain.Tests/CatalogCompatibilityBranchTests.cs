using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Domain.Catalog;
using Moav.Domain.Extraction;
using Moav.Domain.State;

namespace Moav.Domain.Tests;

/// <summary>Reused identifiers across catalog revisions, and the edges of pointer and state handling.</summary>
public sealed class CatalogCompatibilityBranchTests
{
    private static readonly ReportDescriptor Report = new("p", "r", "R", "schema", 1, true, 1000, [], []);

    private static readonly SignalDescriptor Signal =
        new("p", "s", "r", "/s", LogicalValueType.Int32, "S", "m", null, null, null, null, null, [], []);

    private static readonly CatalogManifest Previous = new("1.0", "r1", "a", [], [], [Report], [Signal], []);

    [Fact]
    public void A_report_that_takes_a_signal_id_or_changes_origin_or_scope_needs_a_new_id()
    {
        Assert.Contains("Report 's'", Assert.Single(Check(Previous with { Reports = [Report with { Id = "s" }], Signals = [] })), StringComparison.Ordinal);
        Assert.Contains("Report 'r'", Assert.Single(Check(Previous with { Reports = [Report with { ProviderId = "q" }] })), StringComparison.Ordinal);
        Assert.Contains("Report 'r'", Assert.Single(Check(Previous with { Reports = [Report with { EntityScoped = false }] })), StringComparison.Ordinal);
        Assert.Empty(Check(Previous with { Reports = [Report with { DisplayName = "renamed" }] }));
    }

    [Fact]
    public void A_signal_that_takes_a_report_id_is_refused()
    {
        Assert.Contains("reuses a report ID", Assert.Single(Check(Previous with { Reports = [], Signals = [Signal with { Id = "r" }] })), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(null, "a", false)]
    [InlineData("a", null, false)]
    public void Missing_enum_symbols_compare_as_none(string? before, string? after, bool compatible)
    {
        SignalDescriptor Enumeration(string? symbol) =>
            Signal with { ValueType = LogicalValueType.Enum, EnumValues = symbol is null ? null : [symbol] };

        var errors = CatalogCompatibility.Check(Previous with { Signals = [Enumeration(before)] }, Previous with { Signals = [Enumeration(after)] });

        Assert.Equal(compatible, errors.Count == 0);
    }

    [Fact]
    public void Schemas_are_compared_only_when_both_manifests_carry_them()
    {
        var schema = new SchemaDescriptor("schema", 1, JsonDocument.Parse("{}").RootElement);
        var changed = schema with { Schema = JsonDocument.Parse("""{"type":"object"}""").RootElement };

        Assert.Empty(CatalogCompatibility.Check(Previous with { Schemas = [schema] }, Previous with { Schemas = null }));
        Assert.Empty(CatalogCompatibility.Check(Previous with { Schemas = null }, Previous with { Schemas = [changed] }));
        Assert.Single(CatalogCompatibility.Check(Previous with { Schemas = [schema] }, Previous with { Schemas = [changed] }));
    }

    [Theory]
    [InlineData("/a/")]
    [InlineData("/a/1234567890")]
    [InlineData("/a/:")]
    public void A_token_that_is_not_an_index_is_absent_from_an_array(string path)
    {
        using var document = JsonDocument.Parse("""{"a":[1]}""");

        Assert.Equal(PointerResolution.Absent, JsonPointer.Parse(path).Resolve(document.RootElement, out _));
    }

    [Fact]
    public void Parsing_an_invalid_pointer_throws()
    {
        Assert.Throws<FormatException>(() => JsonPointer.Parse("a"));
    }

    [Fact]
    public void Restoration_moves_only_restored_observations_to_the_initial_boundary()
    {
        var empty = new SignalStateCell();
        empty.CompleteRestoration();
        Assert.Null(empty.Latest);

        var live = new SignalStateCell();
        live.Offer(Observation(7));
        live.CompleteRestoration();
        Assert.Equal(7, live.Latest!.IngestionSequence);

        var restored = new SignalStateCell();
        restored.Offer(Observation(7) with { RestoredFrom = new("gw-0", 7) });
        restored.CompleteRestoration();
        Assert.Equal(0, restored.Latest!.IngestionSequence);
        Assert.Equal(0, restored.LastArrival!.IngestionSequence);
        Assert.Equal(0, restored.LastValid!.IngestionSequence);
    }

    private static IReadOnlyList<string> Check(CatalogManifest candidate) => CatalogCompatibility.Check(Previous, candidate);

    private static SignalObservation Observation(long sequence) => new(
        "p", null, "s", "r", "o", "1", "gw-1", sequence, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
        JsonSerializer.SerializeToElement(1), Availability.Present, Validity.Valid, ObservationFlags.None);
}
