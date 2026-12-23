using System.Net;
using System.Text.Json;
using Moav.Contracts.Identity;
using Moav.Contracts.Serialization;

namespace Moav.Client.Tests;

public sealed class ValueSemanticsTests
{
    internal static string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".json"));

    public static TheoryData<string, string, bool> Cases()
    {
        var cases = new TheoryData<string, string, bool>();
        foreach (var row in JsonElement.Parse(Read("values")).EnumerateArray())
        {
            var type = row.GetProperty("valueType").GetString()!;
            foreach (var outcome in new[] { "accept", "reject" })
            {
                foreach (var token in row.GetProperty(outcome).EnumerateArray())
                {
                    cases.Add(type, token.GetString()!, outcome == "accept");
                }
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Current_values_follow_discovered_type(string type, string token, bool accept)
    {
        var ct = TestContext.Current.CancellationToken;
        var descriptor = type == "enum" ? "\"enum\",\"enumValues\":[\"blue\",\"green\"]" : JsonSerializer.Serialize(type);
        var catalog = Read("catalog").Replace("\"$type\"", descriptor, StringComparison.Ordinal);
        var current = Read("current").Replace("\"$token\"", token, StringComparison.Ordinal);
        var handler = new FakeHandler((_, attempt) => FakeHandler.Json(HttpStatusCode.OK, attempt == 1 ? catalog : current));
        using var http = new HttpClient(handler);
        await using var client = new CommunicationClient(new CommunicationClientOptions { BaseAddress = new Uri("http://gateway.test/") }, http);
        var manifest = await client.GetCatalogAsync(cancellationToken: ct);
        Assert.Equal(type, Assert.Single(manifest.Signals).ValueType.ToString(), ignoreCase: true);
        var key = new StreamKey("lab.sky", "orb-1", "sky.sample");
        var query = client.QueryCurrentSignalsAsync([key], ct);
        if (!accept)
        {
            await Assert.ThrowsAsync<MoavConnectionException>(() => query);
            return;
        }

        var state = Assert.Single((await query).Items);
        var request = JsonElement.Parse(handler.Requests.Last().Body!).GetProperty("streams")[0];
        Assert.Equal(key.Id, request.GetProperty("signalId").GetString());
        Assert.False(request.TryGetProperty("id", out _));
        var latest = Assert.IsType<Moav.Contracts.Observations.SignalObservation>(state.Latest);
        Assert.Equal(key, new StreamKey(latest.ProviderId, latest.EntityId, latest.SignalId));
        Assert.Equal("sky.report", latest.ReportId);
        Assert.Equal("parent-42", latest.ObservationRef);
        Assert.Equal(manifest.Revision, latest.CatalogRevision);
        Assert.Equal(9007199254740993L, latest.IngestionSequence);
        Assert.Equal("2028-02-29T12:00:00.1000001Z", UtcTimestamp.ToWire(latest.ReceivedTimestamp));
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(token), latest.Value!.Value));
    }
}
