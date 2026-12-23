using System.Text.Json;
using System.Text.Json.Nodes;
using Moav.Application.Catalog;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Application.Tests;

public class CatalogConformanceTests
{
    private static JsonNode Read(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "catalog-conformance", file)))!;

    private static ProviderCatalog Combined() => Read("combined.json").Deserialize<ProviderCatalog>(MoavJson.Options)!;

    [Fact]
    public void Reports_retain_origin_and_revision_independently_of_adapter()
    {
        var compiled = CatalogCompiler.Compile(Combined(), "lab.adapter");
        Assert.Equal("lab.adapter", compiled.Manifest.AdapterInstanceId);
        Assert.False(compiled.HasSource("lab.adapter"));
        Assert.True(compiled.HasEntity("lab.east", "pod"));
        Assert.True(compiled.HasEntity("lab.west", "pod"));
        Assert.False(compiled.HasEntity("lab.west", "Pod"));
        Assert.False(compiled.TryGetReport("lab.west", "east.scan", out _));
        Assert.True(compiled.TryGetReport("lab.west", "west.scan", out var west));
        Assert.Equal("west-r2", west.SourceRevision);
        Assert.Empty(west.Signals);
        Assert.True(compiled.TryGetReport("lab.east", "east.scan", out var east));
        Assert.Equal("east-r2", east.SourceRevision);
        Assert.Throws<NotSupportedException>(() => ((IList<SignalPlan>)east.Signals).Clear());
    }

    [Fact]
    public void Accepts_256_character_namespaced_signal()
    {
        var c = Combined();
        var id = "x." + new string('a', 254);
        var compiled = CatalogCompiler.Compile(c with { Signals = [c.Signals[0] with { Id = id }] }, "lab.adapter");
        Assert.True(compiled.TryGetSignal("lab.east", id, out _));
    }

    [Fact]
    public void Invalid_fixture_overrides_block_publication()
    {
        foreach (var change in Read("invalid.json").AsArray())
        {
            var catalog = Read("combined.json");
            var descriptor = catalog[change!["collection"]!.ToString()]![0]!.AsObject();
            var field = change["field"]!.ToString();
            if (change["value"] is { } value)
            {
                descriptor[field] = value.DeepClone();
            }
            else
            {
                descriptor.Remove(field);
            }

            var candidate = catalog.Deserialize<ProviderCatalog>(MoavJson.Options)!;
            var error = Assert.Throws<CatalogValidationException>(() => CatalogCompiler.Compile(candidate, "lab.adapter"));
            Assert.Contains(change["error"]!.ToString(), error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("[4]", Availability.Absent)]
    [InlineData("[4,null]", Availability.Null)]
    [InlineData("[4,7]", Availability.Present)]
    public void Only_declared_arrays_and_indices_are_extracted(string samples, Availability availability)
    {
        var fixture = new TestFixture(catalog: Combined());
        var data = JsonSerializer.Deserialize<JsonElement>("{\"box/a\":{\"~samples\":" + samples + "},\"extra\":42}");
        var report = new IncomingReport("lab.east", "pod", "east.scan", 1, data);
        var result = fixture.Processor.Process(report);
        Assert.True(result.Accepted);
        Assert.Equal(2, result.Signals.Count);
        Assert.Equal(samples, result.Signals.Single(s => s.SignalId == "east.samples").Value!.Value.GetRawText());
        var second = result.Signals.Single(s => s.SignalId == "east.second");
        Assert.Equal(availability, second.Availability);
        if (availability == Availability.Present)
        {
            Assert.Equal(7, second.Value!.Value.GetInt32());
        }

        var west = fixture.Processor.Process(new IncomingReport("lab.west", "pod", "west.scan", 1, data));
        Assert.True(west.Accepted);
        Assert.Empty(west.Signals);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"box/a\":{}}")]
    [InlineData("{\"box/a\":{\"~samples\":[true]}}")]
    public void Required_fields_and_item_types_are_enforced_through_local_refs(string payload)
    {
        var fixture = new TestFixture(catalog: Combined());
        var report = new IncomingReport("lab.east", "pod", "east.scan", 1, JsonSerializer.Deserialize<JsonElement>(payload));
        Assert.False(fixture.Processor.Process(report).Accepted);
    }
}
