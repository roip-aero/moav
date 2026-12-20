using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Quality;
using Moav.Contracts.Subscriptions;
using Moav.Provider.Abstractions;

namespace Moav.Contracts.Tests;

/// <summary>Published contract values must not change when callers mutate inputs or dispose source documents.</summary>
public class OwnershipTests
{
    [Fact]
    public void Descriptors_copy_caller_collections()
    {
        var tags = new List<string> { "sample" };
        var categories = new List<string> { "Overview" };
        var enumValues = new List<string> { "idle" };
        var signal = new SignalDescriptor("example.source", "example.phase", "example.report", "/phase", LogicalValueType.Enum, "Phase", null, null, enumValues, null, null, null, categories, tags);
        var source = new SourceDescriptor("example.source", "Example", "r1", tags);

        tags.Add("mutated");
        categories.Clear();
        enumValues.Add("warp");

        Assert.Equal(["sample"], signal.Tags);
        Assert.Equal(["Overview"], signal.CategoryPath);
        Assert.Equal(["idle"], signal.EnumValues!);
        Assert.Equal(["sample"], source.Capabilities);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)signal.Tags).Add("x"));
    }

    [Fact]
    public void With_expressions_also_snapshot_collections()
    {
        var source = new SourceDescriptor("example.source", "Example", "r1", ["a"]);
        var replacement = new List<string> { "b" };
        var changed = source with { Capabilities = replacement };
        replacement.Add("c");
        Assert.Equal(["b"], changed.Capabilities);
    }

    [Fact]
    public void Catalogs_copy_their_descriptor_lists()
    {
        var sources = new List<SourceDescriptor> { new("example.source", "Example", "r1", []) };
        var manifest = new CatalogManifest("1.0", "r1", "example.adapter", sources, [], [], [], null);
        var providerCatalog = new ProviderCatalog("r1", sources, [], [], [], []);

        sources.Clear();

        Assert.Single(manifest.Sources);
        Assert.Single(providerCatalog.Sources);
    }

    [Fact]
    public void Json_payloads_outlive_their_source_documents()
    {
        SchemaDescriptor schema;
        SignalObservation observation;
        ReportObservation report;
        using (var doc = JsonDocument.Parse("""{"type":"object","v":42}"""))
        {
            schema = new SchemaDescriptor("example.report", 1, doc.RootElement);
            observation = new SignalObservation("example.source", null, "example.level", "example.report", "occ-1", "r1", "gw-1", 1,
                null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, doc.RootElement.GetProperty("v"), Availability.Present, Validity.Valid, ObservationFlags.SourceTimeUnavailable);
            report = new ReportObservation("example.source", null, "example.report", "r1", 1, null, null, "gw-1", 1, "occ-1",
                null, DateTimeOffset.UnixEpoch, doc.RootElement, Validity.Valid, ObservationFlags.None);
        }

        Assert.Equal("object", schema.Schema.GetProperty("type").GetString());
        Assert.Equal(42, observation.Value!.Value.GetInt32());
        Assert.Equal(42, report.Data.GetProperty("v").GetInt32());
    }

    [Fact]
    public void Envelopes_copy_their_item_lists()
    {
        var streams = new List<StreamKey> { new("example.source", "unit-1", "example.level") };
        var request = new SubscribeSignalsRequest("s1", streams);
        var query = new CurrentSignalsQuery(streams);
        streams.Clear();
        Assert.Single(request.Streams);
        Assert.Single(query.Streams);
    }
}
