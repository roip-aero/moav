using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Provider.Abstractions;
using Moav.Provider.Conformance.Tests.Harness;
using Moav.Provider.Demo;

namespace Moav.Provider.Conformance.Tests.Composition;

public sealed partial class CompositionTests
{
    private sealed class Metadata(ProviderCatalog catalog) : IMetadataProvider
    {
        public ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(catalog);
    }

    [Theory]
    [InlineData("a", "b+c", "demo.uav-a", "r1")]
    [InlineData("a+b", "c", "demo.other", "r1")]
    [InlineData("a+b", "c", "demo.uav-a", "r2")]
    public async Task Revision_distinguishes_component_boundaries_and_identity(string left, string right, string origin, string revision)
    {
        var baseline = await Compose("a+b", "c", "demo.uav-a", "r1");
        Assert.NotEqual(baseline, await Compose(left, right, origin, revision));

        static async Task<string> Compose(string first, string second, string id, string version)
        {
            var profile = Fakes.SourceProfile.For("A") with { Origin = id };
            await using var a = new Fakes.ControlledSource(profile, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), 1);
            await using var trio = new RealTrio();
            var part = profile.Catalog();
            var one = part with { Revision = first, Sources = [part.Sources[0] with { Revision = version }] };
            var two = (await trio.B.Source.Metadata.LoadCatalogAsync(Token)) with { Revision = second };
            await using var demo = new DemoProvider([
                Bind(DemoRole.UavA, a) with { Metadata = new Metadata(one) },
                trio.B.Source with { Metadata = new Metadata(two) }, trio.Station.Source]);
            return (await demo.LoadCatalogAsync(Token)).Revision;
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("duplicate")]
    [InlineData("report")]
    [InlineData("signal")]
    [InlineData("cross-kind")]
    [InlineData("schema")]
    [InlineData("missing-schema")]
    [InlineData("owner")]
    [InlineData("target")]
    [InlineData("operation")]
    [InlineData("operation-kind")]
    [InlineData("operation-owner")]
    [InlineData("operation-input")]
    [InlineData("operation-output")]
    [InlineData("operation-executor")]
    [InlineData("local-entity")]
    public async Task Validates_before_publishing(string change)
    {
        await using var trio = new RealTrio();
        await using var other = new RealTrio();
        var left = await trio.A.Source.Metadata.LoadCatalogAsync(Token);
        var right = await trio.B.Source.Metadata.LoadCatalogAsync(Token);
        var signal = right.Signals[0];
        var operations = right.Operations!;
        var operation = operations[0];
        ProviderCatalog Replace(Contracts.Catalog.OperationDescriptor changed) =>
            right with { Operations = [changed, .. operations.Skip(1)] };
        var candidate = change switch
        {
            "missing" => null!,
            "empty" => right with { Sources = [] },
            "report" => right with
            {
                Reports = [right.Reports[0] with { Id = left.Reports[0].Id }],
                Signals = [signal with { ReportId = left.Reports[0].Id }],
            },
            "signal" => right with { Signals = [signal with { Id = left.Signals[0].Id }] },
            "cross-kind" => right with { Signals = [signal with { Id = left.Reports[0].Id }] },
            "schema" => right with { Schemas = [.. right.Schemas, left.Schemas[0] with { Schema = right.Schemas[0].Schema }] },
            "missing-schema" => right with { Schemas = [] },
            "owner" => right with { Entities = [right.Entities[0] with { ProviderId = left.Sources[0].ProviderId }] },
            "target" => right with { Signals = [signal with { ReportId = left.Reports[0].Id }] },
            "operation" => Replace(operation with { Id = left.Operations![0].Id }),
            "operation-kind" => Replace(operation with { Id = left.Signals[0].Id }),
            "operation-owner" => Replace(operation with { ProviderId = left.Sources[0].ProviderId }),
            "operation-input" => Replace(operation with { InputSchema = new("b.missing", 1) }),
            // A schema of another origin does not resolve a reference.
            "operation-output" => Replace(operation with { OutputSchema = left.Operations![0].OutputSchema }),
            "duplicate" or "operation-executor" => right,
            _ => right with { Entities = [right.Entities[0] with { Id = left.Entities[0].Id }] },
        };
        var second = change == "duplicate"
            ? other.A.Source with { Role = DemoRole.UavB }
            : trio.B.Source with
            {
                Metadata = new Metadata(candidate),
                Operations = change == "operation-executor" ? null : trio.B.Source.Operations,
            };
        await using var demo = new DemoProvider([trio.A.Source, second, trio.Station.Source]);
        if (change == "local-entity")
        {
            var catalog = await demo.LoadCatalogAsync(Token);
            Assert.Equal(2, catalog.Entities.Count(e => e.Id == "unit-a"));
            Assert.Same(catalog, await demo.LoadCatalogAsync(Token));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => demo.LoadCatalogAsync(Token).AsTask());
            await Assert.ThrowsAsync<InvalidDataException>(() => demo.InitializeAsync(Token));
            Assert.Equal(0, demo.ActiveWorkers);
            Assert.All(demo.Current.Sources, s => Assert.Equal(SourceConnectivity.Initializing, s.Connectivity));
        }
    }

    [Fact]
    public async Task Catalog_merges_operations_and_preserves_each_source()
    {
        await using var trio = new RealTrio();
        var parts = new List<ProviderCatalog>();
        foreach (var source in trio.All)
        {
            parts.Add(await source.Source.Metadata.LoadCatalogAsync(Token));
        }

        var catalog = await trio.Demo.LoadCatalogAsync(Token);

        Assert.Equal(["demo.uav-a", "demo.uav-b", "demo.station"], catalog.Sources.Select(s => s.ProviderId));
        Assert.Equal(parts.Select(p => p.Sources[0].Revision), catalog.Sources.Select(s => s.Revision));
        Assert.Equal(3, catalog.Entities.Count);
        Assert.Equal(parts.SelectMany(p => p.Operations!).Select(o => o.Id), catalog.Operations!.Select(o => o.Id));
        Assert.All(parts.SelectMany(p => p.Schemas), schema => Assert.Contains(catalog.Schemas, s =>
            s.SchemaId == schema.SchemaId && s.Version == schema.Version && JsonElement.DeepEquals(s.Schema, schema.Schema)));
        // One comparable count signal per origin, under distinct IDs.
        var comparable = catalog.Signals.Where(s => s.Unit == "count" && s.Tags.Contains("comparable")).ToArray();
        Assert.Equal(catalog.Sources.Select(s => s.ProviderId), comparable.Select(s => s.ProviderId));
        Assert.Distinct(comparable.Select(s => s.Id));
        CatalogCompiler.Compile(catalog, "demo.combined");
    }
}
