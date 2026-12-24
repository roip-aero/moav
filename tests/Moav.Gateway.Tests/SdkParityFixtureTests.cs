using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests;

/// <summary>Proves the shared <c>sdk-parity</c> fixture against the real gateway.</summary>
public sealed class SdkParityFixtureTests
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "fixtures", "sdk-parity", "v1");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Gateway_reproduces_reports_wire_responses_and_typed_reads()
    {
        var cases = Load("cases.json");
        var wire = Load("wire.json");
        var clock = new FakeTimeProvider(DateTimeOffset.Parse(cases["admittedAt"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));
        await using var factory = new ScriptedGatewayFactory(new(Catalog())) { Clock = clock };
        await factory.WaitUntilReadyAsync();
        var processor = factory.Runtime.Data!.Processor;
        foreach (var item in cases["reports"]!.AsArray())
        {
            var result = processor.Process(Report(item!["report"]!));
            Assert.Equal(item["rejection"]?.ToString(), result.RejectionCode);
        }

        using var client = factory.CreateClient();
        foreach (var (name, route) in new[] { ("signals", "/api/v1/current/signals/query"), ("reports", "/api/v1/current/reports/query") })
        {
            using var response = await client.PostAsJsonAsync(new Uri(route, UriKind.Relative), wire[name]!["request"], Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var text = (await response.Content.ReadAsStringAsync(Ct))
                .Replace(factory.Runtime.GatewaySessionId, cases["gatewaySessionId"]!.ToString(), StringComparison.Ordinal);
            Assert.True(JsonNode.DeepEquals(wire[name]!["response"], JsonNode.Parse(text)), $"{name} response differs: {text}");
        }

        var signals = wire["signals"]!["response"]!["items"]!.AsArray();
        var descriptors = Catalog().Signals.ToDictionary(signal => signal.Id);
        var version = Assert.Single(Catalog().Reports).SchemaVersion;
        foreach (var read in cases["typedReads"]!.AsArray())
        {
            var state = Assert.Single(signals, item => item!["entityId"]!.ToString() == read!["entityId"]!.ToString() &&
                item["signalId"]!.ToString() == read["signalId"]!.ToString())!.AsObject();
            var descriptor = descriptors[read!["signalId"]!.ToString()];
            var type = JsonSerializer.SerializeToNode(descriptor.ValueType, MoavJson.Options)!.ToString();
            var outcome = read["requestedType"]!.ToString() != type ? "typeMismatch"
                : read["schemaVersion"]!.GetValue<int>() != version ? "schemaMismatch"
                : state["latest"] is not { } latest ? "unavailable"
                : latest["availability"]!.ToString() switch { "present" => "value", var other => other };
            Assert.Equal(read["outcome"]!.ToString(), outcome);
            if (outcome == "value")
            {
                Assert.True(JsonNode.DeepEquals(read["value"], state["latest"]!["value"]), read["name"]!.ToString());
            }

            if (outcome is "null" or "absent")
            {
                Assert.True(JsonNode.DeepEquals(read["lastValid"], state["lastValid"]!["value"]), read["name"]!.ToString());
                Assert.Equal(outcome == "null", state["latest"]!.AsObject().ContainsKey("value"));
            }
        }
    }

    [Fact]
    public async Task Bounded_recovery_over_the_checkpoint_snapshot_reaches_the_expected_snapshot()
    {
        var cases = Load("cases.json");
        var recovery = cases["recovery"]!;
        var wire = Load("wire.json");
        var provider = new ScriptedProvider(Catalog());
        await using var factory = new ScriptedGatewayFactory(provider, new() { ["History:Enabled"] = "true" });
        await factory.WaitUntilReadyAsync();
        using var client = factory.CreateClient();
        var baseline = cases["reports"]!.AsArray().Where(item => item!["rejection"] is null).ToList();
        foreach (var item in baseline)
        {
            provider.Emit(Report(item!["report"]!));
        }

        var checkpoint = await CommittedAsync(client, baseline.Count);
        var state = new Dictionary<string, (JsonNode Latest, JsonNode? LastValid)>(StringComparer.Ordinal);
        using (var snapshot = await client.PostAsJsonAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), wire["signals"]!["request"], Ct))
        {
            var body = await snapshot.Content.ReadFromJsonAsync<JsonNode>(Ct);
            foreach (var item in body!["items"]!.AsArray().Where(item => item!["latest"] is not null))
            {
                state[Key(item!)] = (item!["latest"]!.DeepClone(), item["lastValid"]?.DeepClone());
            }
        }

        var missed = recovery["missed"]!.AsArray();
        foreach (var report in missed)
        {
            provider.Emit(Report(report!));
        }

        await CommittedAsync(client, baseline.Count + missed.Count);
        JsonNode? through = null;
        var after = checkpoint;
        var pages = 0;
        bool more;
        do
        {
            using var response = await client.PostAsJsonAsync(new Uri("/api/v1/history/recovery/query", UriKind.Relative),
                new { after, through, limit = recovery["pageLimit"]!.GetValue<int>() }, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = (await response.Content.ReadFromJsonAsync<JsonNode>(Ct))!;
            if (pages++ == 0)
            {
                // Arrives after the bound is fixed.
                provider.Emit(Report(recovery["beyondBound"]!));
                await CommittedAsync(client, baseline.Count + missed.Count + 1);
            }

            through = page["through"]!.DeepClone();
            more = page["hasMore"]!.GetValue<bool>();
            foreach (var occurrence in page["items"]!.AsArray())
            {
                after = occurrence!["position"]!.DeepClone();
                foreach (var signal in occurrence["signals"]!.AsArray())
                {
                    if (signal!["flags"]!.AsArray().Any(flag => flag!.ToString() is "duplicate" or "outOfOrder"))
                    {
                        continue;
                    }

                    var key = Key(signal);
                    var lastValid = signal["availability"]!.ToString() == "present" ? signal : state.GetValueOrDefault(key).LastValid;
                    state[key] = (signal.DeepClone(), lastValid?.DeepClone());
                }
            }
        }
        while (more);

        Assert.Equal(missed.Count, pages);
        var expected = recovery["expectedSnapshot"]!.AsArray();
        Assert.Equal(expected.Count, state.Count);
        foreach (var item in expected)
        {
            var (latest, lastValid) = state[Key(item!)];
            Assert.Equal(item!["availability"]!.ToString(), latest["availability"]!.ToString());
            Assert.Equal(item.AsObject().ContainsKey("value"), latest.AsObject().ContainsKey("value"));
            Assert.True(JsonNode.DeepEquals(item["value"], latest["value"]), Key(item));
            Assert.True(JsonNode.DeepEquals(item["lastValid"], lastValid!["value"]), Key(item));
            Assert.Equal(item["sourceTimestamp"]!.ToString(), latest["sourceTimestamp"]!.ToString());
        }
    }

    private static async Task<JsonNode> CommittedAsync(HttpClient client, int occurrences)
    {
        JsonNode? position = null;
        await Eventually.TrueAsync(async () =>
        {
            // The recorder commits asynchronously: wait until the whole recorded range holds every occurrence.
            using var page = await client.PostAsJsonAsync(new Uri("/api/v1/history/reports/query", UriKind.Relative), new
            {
                streams = new[] { new { providerId = "demo.parity", entityId = "rig-1", reportId = "parity.packet" } },
                from = "2026-01-01T00:00:00Z",
                to = "2026-01-02T00:00:00Z"
            }, Ct);
            var body = (await page.Content.ReadFromJsonAsync<JsonNode>(Ct))!;
            Assert.True(page.IsSuccessStatusCode, body.ToJsonString());
            if (body["items"]![0]!["items"]!.AsArray().Count != occurrences)
            {
                return false;
            }

            // Read the position only now, so it covers every occurrence just seen.
            using var availability = await client.GetAsync(new Uri("/api/v1/history/availability", UriKind.Relative), Ct);
            position = (await availability.Content.ReadFromJsonAsync<JsonNode>(Ct))!["committedPosition"]!.DeepClone();
            return true;
        }, $"{occurrences} recorded occurrences");
        return position!;
    }

    private static string Key(JsonNode node) => node["entityId"]!.ToString() + "/" + node["signalId"]!.ToString();

    private static JsonNode Load(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(Root, name)))!;

    private static ProviderCatalog Catalog() =>
        JsonSerializer.Deserialize<ProviderCatalog>(File.ReadAllText(Path.Combine(Root, "catalog.json")), MoavJson.Options)!;

    private static IncomingReport Report(JsonNode node) =>
        JsonSerializer.Deserialize<IncomingReport>(Encoding.UTF8.GetBytes(node.ToJsonString()), MoavJson.Options)!;
}
