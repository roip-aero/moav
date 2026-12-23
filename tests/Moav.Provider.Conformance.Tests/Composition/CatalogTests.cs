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
            await using var b = Sources.Fake("B");
            await using var station = Sources.Fake("Station");
            var part = profile.Catalog();
            var one = part with { Revision = first, Sources = [part.Sources[0] with { Revision = version }] };
            var two = (await b.LoadCatalogAsync(Token)) with { Revision = second };
            await using var demo = new DemoProvider([
                Bind(DemoRole.UavA, a) with { Metadata = new Metadata(one) },
                Bind(DemoRole.UavB, b) with { Metadata = new Metadata(two) }, Bind(DemoRole.Station, station)]);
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
    [InlineData("local-entity")]
    public async Task Validates_before_publishing(string change)
    {
        await using var a = Sources.Fake("A");
        await using var b = Sources.Fake(change == "duplicate" ? "A" : "B");
        await using var station = Sources.Fake("Station");
        var left = await a.LoadCatalogAsync(Token);
        var right = await b.LoadCatalogAsync(Token);
        var signal = right.Signals[0];
        var candidate = change switch
        {
            "missing" => null!,
            "empty" => right with { Sources = [] },
            "duplicate" => left,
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
            _ => right with { Entities = [right.Entities[0] with { Id = left.Entities[0].Id }] },
        };
        await using var demo = new DemoProvider([Bind(DemoRole.UavA, a),
            Bind(DemoRole.UavB, b) with { Metadata = new Metadata(candidate) }, Bind(DemoRole.Station, station)]);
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
}
