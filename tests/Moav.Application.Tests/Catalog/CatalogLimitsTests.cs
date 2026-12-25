using Moav.Application.Catalog;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests;

/// <summary>Catalog ceilings (operations.md "Resource ceilings").</summary>
public sealed class CatalogLimitsTests
{
    // The fixture's one entity-scoped report with copies of one numeric signal: each entity gets signals + 1 streams.
    private static ProviderCatalog Catalog(int entities, int signals)
    {
        var fixture = TestFixture.LoadCatalog();
        var signal = fixture.Signals.Single(s => s.Id == "a.reading-x");
        return fixture with
        {
            Entities = [.. Enumerable.Range(0, entities).Select(i => fixture.Entities[0] with { Id = $"unit-{i}" })],
            Signals = [.. Enumerable.Range(0, signals).Select(i => signal with { Id = $"a.copy-{i}" })],
        };
    }

    // Adds a source-level report without signals: exactly one more stream.
    private static ProviderCatalog WithSourceReport(ProviderCatalog catalog) =>
        catalog with { Reports = [.. catalog.Reports, catalog.Reports[0] with { Id = "a.site", EntityScoped = false }] };

    private static CompiledCatalog Compile(ProviderCatalog catalog, CatalogLimits? limits = null) =>
        CatalogCompiler.Compile(catalog, "example.adapter", limits: limits);

    [Fact]
    public void Default_limits_are_one_hundred_entities_and_one_hundred_thousand_streams()
    {
        Assert.Equal(100, CatalogLimits.Default.MaxEntities);
        Assert.Equal(100_000, CatalogLimits.Default.MaxStreamIdentities);
    }

    [Fact]
    public void Exactly_one_hundred_entities_are_accepted_and_one_more_is_refused()
    {
        Assert.Equal(100, Compile(Catalog(100, 1)).Manifest.Entities.Count);

        var error = Assert.Throws<CatalogValidationException>(() => Compile(Catalog(101, 1)));

        var message = Assert.Single(error.Errors);
        Assert.Contains("entity limit of 100", message, StringComparison.Ordinal);
        Assert.Contains("Gateway:MaxEntities", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Exactly_one_hundred_thousand_stream_identities_are_accepted_and_one_more_is_refused()
    {
        var atLimit = Catalog(100, 999);
        Assert.Equal(999, Compile(atLimit).Manifest.Signals.Count);

        var error = Assert.Throws<CatalogValidationException>(() => Compile(WithSourceReport(atLimit)));

        var message = Assert.Single(error.Errors);
        Assert.Contains("100001 active stream identities", message, StringComparison.Ordinal);
        Assert.Contains("stream identity limit of 100000", message, StringComparison.Ordinal);
        Assert.Contains("Gateway:MaxStreamIdentities", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Configured_limits_replace_the_defaults()
    {
        var limits = new CatalogLimits { MaxEntities = 101, MaxStreamIdentities = 202 };
        Assert.Equal(101, Compile(Catalog(101, 1), limits).Manifest.Entities.Count);

        var error = Assert.Throws<CatalogValidationException>(() => Compile(Catalog(102, 1), limits));

        Assert.Equal(2, error.Errors.Count);
    }

    [Fact]
    public void Entities_of_another_source_do_not_multiply_the_streams()
    {
        var catalog = Catalog(2, 3);
        catalog = catalog with
        {
            Sources = [.. catalog.Sources, catalog.Sources[0] with { ProviderId = "test.other" }],
            Entities = [.. catalog.Entities, catalog.Entities[0] with { ProviderId = "test.other" }],
        };

        // Two entities of the reporting source times (one report + three signals).
        Compile(catalog, new CatalogLimits { MaxStreamIdentities = 8 });
        Assert.Throws<CatalogValidationException>(() => Compile(catalog, new CatalogLimits { MaxStreamIdentities = 7 }));
    }
}
