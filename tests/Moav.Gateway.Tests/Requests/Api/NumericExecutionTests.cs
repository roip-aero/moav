using System.Text.Json.Nodes;
using static Moav.Gateway.Tests.Requests.Api.RequestGatewayFactory;

namespace Moav.Gateway.Tests.Requests.Api;

public sealed class NumericExecutionTests
{
    [Fact]
    public async Task Equivalent_counts_execute_identically_and_replay()
    {
        await using var host = new ExecutingGateway();
        await host.WaitUntilReadyAsync();
        using var client = host.CreateClient();
        JsonNode? samples = null;
        foreach (var number in new[] { "5", "5.0", "5e0", "50e-1" })
        {
            var body = Submission("numeric-" + number, change: b => b["input"]!["count"] = JsonNode.Parse(number));
            var id = await SubmitAsync(client, body);
            var path = "requests/" + id;
            await Eventually.TrueAsync(async () => (await GetAsync(client, path))["outcome"] is not null,
                "synthetic completion", ProviderGatewayFactory.HangGuard);
            var detail = await GetAsync(client, path);
            Assert.Equal("succeeded", (string?)detail["status"]);
            var result = detail["outcome"]!["result"]!["samples"]!;
            Assert.Equal(5, result.AsArray().Count);
            samples ??= result;
            Assert.True(JsonNode.DeepEquals(samples, result));
            body["input"]!["count"] = 5;
            Assert.Equal(id, await SubmitAsync(client, body));
        }
    }

    private sealed class ExecutingGateway() : ProviderGatewayFactory(new()
    {
        ["Provider:CatalogPath"] = Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", "operations-catalog.json"),
        ["Provider:InstanceId"] = Adapter,
    });
}
