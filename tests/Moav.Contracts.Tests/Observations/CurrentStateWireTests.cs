using System.Text.Json;
using System.Text.Json.Nodes;
using Moav.Contracts.History;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;

namespace Moav.Contracts.Tests.Observations;

public sealed class CurrentStateWireTests
{
    private static JsonNode Wire() => JsonNode.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "fixtures", "sdk-parity", "v1", "wire.json")))!;

    private static void AssertRoundTrip<T>(JsonNode expected)
    {
        var value = expected.Deserialize<T>(MoavJson.Options);
        Assert.NotNull(value);
        var actual = JsonSerializer.SerializeToNode(value, MoavJson.Options);
        Assert.True(JsonNode.DeepEquals(expected, actual), actual!.ToJsonString());
    }

    [Fact]
    public void Shared_signal_and_report_wire_shapes_round_trip_without_loss()
    {
        var wire = Wire();
        AssertRoundTrip<CurrentSignalsQuery>(wire["signals"]!["request"]!);
        AssertRoundTrip<CurrentSignalsResult>(wire["signals"]!["response"]!);
        AssertRoundTrip<CurrentReportsQuery>(wire["reports"]!["request"]!);
        AssertRoundTrip<CurrentReportsResult>(wire["reports"]!["response"]!);
    }

    [Fact]
    public void Report_query_copies_its_streams_and_treats_a_missing_list_as_empty()
    {
        var streams = new List<ReportKey> { new("origin", null, "origin.report") };
        var query = new CurrentReportsQuery(streams);
        streams.Clear();
        Assert.Single(query.Streams);
        Assert.Empty(JsonSerializer.Deserialize<CurrentReportsQuery>("{}", MoavJson.Options)!.Streams);
    }
}
