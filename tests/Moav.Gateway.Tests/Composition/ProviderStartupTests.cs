using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Moav.Contracts.Identity;
using Moav.Contracts.Requests;
using Moav.Contracts.Serialization;

namespace Moav.Gateway.Tests.Composition;

/// <summary>Every provider type starts to ready and is read through the public API alone.</summary>
public sealed class ProviderStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Gateway(string type, string? dataset = null) : ProviderGatewayFactory(Settings(type, dataset))
    {
        private static Dictionary<string, string?> Settings(string type, string? dataset)
        {
            var settings = new Dictionary<string, string?> { ["Provider:Type"] = type };
            if (dataset is not null)
            {
                settings["Provider:Dataset"] = dataset;
            }

            return settings;
        }
    }

    [Theory]
    [InlineData("SyntheticUavA", null, "synthetic-uav-a", new[] { "demo.uav-a" })]
    [InlineData("SyntheticUavA", "Simulation", "synthetic-uav-a", new[] { "demo.uav-a" })]
    [InlineData("SyntheticUavB", null, "synthetic-uav-b", new[] { "demo.uav-b" })]
    [InlineData("GroundStation", null, "ground-station", new[] { "demo.station" })]
    [InlineData("Demo", null, "demo.combined", new[] { "demo.uav-a", "demo.uav-b", "demo.station" })]
    [InlineData("Benchmark", null, "benchmark", new[] { "demo.benchmark" })]
    public async Task Provider_type_serves_catalog_current_values_and_health(
        string type, string? dataset, string instance, string[] origins)
    {
        await using var gateway = new Gateway(type, dataset);
        await gateway.WaitUntilReadyAsync();
        using var client = gateway.CreateClient();

        var catalog = await GetAsync(client, "catalog");
        Assert.Equal(instance, (string)catalog["adapterInstanceId"]!);
        Assert.Equal(origins, catalog["sources"]!.AsArray().Select(s => (string)s!["providerId"]!));
        if (type == "Benchmark")
        {
            Assert.Equal(5000, catalog["signals"]!.AsArray().Count);
        }

        // One stream per origin, picked from the catalog alone.
        var streams = origins.Select(origin =>
        {
            var signal = catalog["signals"]!.AsArray().First(s => (string)s!["providerId"]! == origin)!;
            var entity = catalog["entities"]!.AsArray().First(e => (string)e!["providerId"]! == origin)!;
            return new StreamKey(origin, (string)entity["id"]!, (string)signal["id"]!);
        }).ToArray();
        await Eventually.TrueAsync(
            async () =>
            {
                using var response = await client.PostAsJsonAsync(
                    new Uri("/api/v1/current/signals/query", UriKind.Relative), new { streams }, MoavJson.Options, Ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var result = (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
                return result["items"]!.AsArray().Count(i => i!["latest"] is not null) == origins.Length;
            },
            "a current value from every origin",
            ProviderGatewayFactory.HangGuard);

        var health = await GetAsync(client, "system/health");
        Assert.Equal("healthy", (string)health["components"]!["provider"]!);
        Assert.Equal(origins, health["sources"]!.AsArray().Select(s => (string)s!["providerId"]!));
        var provider = await GetAsync(client, "system/provider");
        Assert.Equal(instance, (string)provider["adapterInstanceId"]!);
    }

    [Fact]
    public async Task Combined_operations_reach_only_the_owning_origin()
    {
        await using var gateway = new Gateway("Demo");
        await gateway.WaitUntilReadyAsync();
        using var client = gateway.CreateClient();

        var operations = (await GetAsync(client, "operations?limit=100"))["items"]!.AsArray();
        Assert.Equal(
            ["demo.station", "demo.uav-a", "demo.uav-b"],
            operations.Select(o => (string)o!["providerId"]!).Distinct().Order(StringComparer.Ordinal));

        // A mismatched origin is refused at admission.
        using (var refused = await PostAsync(client, "demo.uav-a", "station.sim.pause", "mismatch"))
        {
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }

        using var accepted = await PostAsync(client, "demo.station", "station.sim.pause", "pause");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var id = (string)(await accepted.Content.ReadFromJsonAsync<JsonObject>(Ct))!["requestId"]!;
        await Eventually.TrueAsync(
            async () => (string)(await GetAsync(client, $"requests/{id}"))["status"]! == "succeeded",
            "the pause request succeeds",
            ProviderGatewayFactory.HangGuard);

        var sources = (await GetAsync(client, "system/provider"))["sources"]!.AsArray();
        Assert.Equal(
            ["demo.uav-a:active", "demo.uav-b:active", "demo.station:paused"],
            sources.Select(s => $"{(string)s!["providerId"]!}:{(string)s["activity"]!}"));
        var counts = (await GetAsync(client, "system/diagnostics")).ToJsonString();
        Assert.Contains("demo.uav-b", counts, StringComparison.Ordinal);
    }

    private static async Task<JsonObject> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri("/api/v1/" + path, UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string providerId, string operationId, string key) =>
        client.PostAsJsonAsync(
            new Uri("/api/v1/requests", UriKind.Relative),
            new SubmitRequest(providerId, operationId, 1, key, JsonSerializer.SerializeToElement(new { })),
            MoavJson.Options,
            Ct);
}
