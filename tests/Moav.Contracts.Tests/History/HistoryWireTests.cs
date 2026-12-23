using System.Text.Json;
using Moav.Contracts.History;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;

namespace Moav.Contracts.Tests.History;

public sealed class HistoryWireTests
{
    [Fact]
    public void SharedRawQueryAndItemRoundTripLosslessly()
    {
        var fixture = JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "history-api", "raw.json")));
        var query = fixture.GetProperty("query").Deserialize<HistoryQuery<SignalKey>>(MoavJson.Options)!;
        Assert.Equal(TimeBasis.Source, query.TimeBasis);
        Assert.Equal(3, query.Streams.Distinct().Count());
        Assert.True(query.IncludePrevious);
        Assert.Equal(fixture.GetProperty("maximum").GetInt32(), query.Limit);
        var item = fixture.GetProperty("first");
        var decoded = item.Deserialize<RawItem<SignalObservation>>(MoavJson.Options)!;
        Assert.Equal("18446744073709551615", decoded.Observation.Value!.Value.GetString());
        Assert.True(JsonElement.DeepEquals(item, JsonSerializer.SerializeToElement(decoded, MoavJson.Options)));
    }
}
