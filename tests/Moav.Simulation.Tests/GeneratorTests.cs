using System.Text.Json;
using System.Text.Json.Nodes;
using Moav.Simulation.Generators;
using Moav.Simulation.Scheduling;

namespace Moav.Simulation.Tests;

public sealed class GeneratorTests
{
    private static DatasetGenerator Generator(long seed = 7, string json = Datasets.Full) =>
        new(Datasets.Load(json), seed, Datasets.Start);

    private static string[] Values(DatasetGenerator generator, string field, int count = 50) =>
        [.. Datasets.Samples(generator, count).Where(s => s.ReportId == "test.overview")
            .Select(s => s.Data.GetProperty(field).GetRawText())];

    [Fact]
    public void Equal_dataset_seed_and_start_give_identical_values_and_source_times()
    {
        static string[] Run() => [.. Datasets.Samples(Generator(), 40)
            .Select(s => $"{s.ObservationId} {s.SourceTimestamp:O} {s.Data.GetRawText()}")];

        var first = Run();

        Assert.Equal(first, Run());
        Assert.NotEqual(first, Datasets.Samples(Generator(seed: 8), 40)
            .Select(s => $"{s.ObservationId} {s.SourceTimestamp:O} {s.Data.GetRawText()}"));
        Assert.Equal(Datasets.Start.AddSeconds(3), Datasets.Samples(Generator(), 3)[2].SourceTimestamp);
    }

    [Theory]
    [InlineData("noise")]
    [InlineData("level")]
    [InlineData("wave")]
    [InlineData("phase")]
    [InlineData("samples")]
    public void Adding_or_reordering_generators_does_not_change_a_sequence(string field)
    {
        var expected = Values(Generator(), field);

        var document = Datasets.Node();
        var reports = document["entities"]![0]!["reports"]!.AsArray();
        var data = reports[0]!["data"]!;
        var reversed = new JsonObject
        {
            ["added"] = JsonNode.Parse("""{ "type": "uniform", "id": "added", "min": 0, "max": 1 }"""),
        };
        foreach (var (name, spec) in data["properties"]!.AsObject().Reverse())
        {
            reversed[name] = spec!.DeepClone();
        }

        data["properties"] = reversed;
        var other = reports[0]!.DeepClone();
        other["id"] = "test.other";
        reports.Insert(0, other);

        Assert.Equal(expected, Values(Generator(json: document.ToJsonString()), field, count: 100));
    }

    [Fact]
    public void Every_type_produces_its_shape()
    {
        var samples = Datasets.Samples(Generator(), 200).Select(s => s.Data).ToArray();

        Assert.All(samples, data =>
        {
            Assert.Equal("${1+1}", data.GetProperty("fixed").GetString());
            Assert.InRange(data.GetProperty("noise").GetDouble(), 10, 20);
            Assert.InRange(data.GetProperty("level").GetDouble(), 0, 100);
            Assert.InRange(data.GetProperty("wave").GetDouble(), -11, 11);
            Assert.InRange(data.GetProperty("samples").GetArrayLength(), 1, 3);
            Assert.Equal(JsonValueKind.Null, data.GetProperty("nothing").ValueKind);
        });
        Assert.Equal([0, 5, 10, 0], samples.Take(4).Select(d => d.GetProperty("climb").GetDouble()));
        Assert.Equal([1, 3, 5, 1], samples.Take(4).Select(d => d.GetProperty("count").GetInt64()));
        Assert.Equal([false, true, false, true], samples.Take(4).Select(d => d.GetProperty("flag").GetBoolean()));
        Assert.Equal([1, 2, 2, 2], samples.Take(4).Select(d => d.GetProperty("script").GetInt32()));
        Assert.Equal("2030-01-01T00:00:01.500Z", samples[0].GetProperty("at").GetString());
        Assert.Equal(["busy", "idle"], samples.Select(d => d.GetProperty("phase").GetString()).Distinct().Order());
        Assert.Equal([1, 2, 3], samples.Select(d => d.GetProperty("samples").GetArrayLength()).Distinct().Order());
    }

    [Fact]
    public void A_later_generation_restarts_from_the_seed_and_an_earlier_one_is_ignored()
    {
        var generator = Generator();
        var first = Datasets.Samples(generator, 5).Select(s => s.Data.GetRawText()).ToArray();

        Assert.Equal(first, Datasets.Samples(generator, 5, generation: 2).Select(s => s.Data.GetRawText()));
        Assert.Null(generator.Sample(new ScheduledEvent(0, 1, TimeSpan.FromSeconds(1), 1)));
    }
}
