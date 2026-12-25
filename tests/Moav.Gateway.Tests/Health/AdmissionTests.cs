using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moav.Contracts.Serialization;
using Moav.Gateway.Runtime;
using Moav.Provider.Abstractions;
using static Moav.Gateway.Tests.Requests.Api.RequestGatewayFactory;

namespace Moav.Gateway.Tests.Health;

public sealed class AdmissionTests
{
    [Fact]
    public async Task OnlyRecoveryCapabilitiesBypassOriginConnectivity()
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", "operations-catalog.json");
        var catalog = JsonSerializer.Deserialize<ProviderCatalog>(await File.ReadAllTextAsync(path, token), MoavJson.Options)!;
        var sample = catalog.Operations!.Single(o => o.Id == "a.generate-sample");
        string[] capabilities = ["resume", "reset", "scenario", "statistics", "pause", "step", "speed", "sample"];
        var provider = new ScriptedProvider(catalog with
        {
            Sources = [.. catalog.Sources, catalog.Sources.Single() with { ProviderId = "test.other" }],
            Entities = [.. catalog.Entities, catalog.Entities[0] with { ProviderId = "test.other" }],
            Operations = [sample, sample with { Id = "test.other-sample", ProviderId = "test.other" }, .. capabilities.Select(name =>
                sample with { Id = "test." + name, Capabilities = ["simulation." + name] })]
        });
        await using var factory = new ScriptedGatewayFactory(provider);
        await factory.WaitUntilReadyAsync();
        using var client = factory.CreateClient();
        var ledger = factory.Services.GetRequiredService<GatewayLedger>();
        foreach (var state in Enum.GetValues<SourceConnectivity>())
        {
            provider.Change(sample.ProviderId, state, SourceActivity.Paused);
            var key = state.ToString();
            using var response = await PostAsync(client, Submission(key));
            var allowed = state is SourceConnectivity.Connected or SourceConnectivity.Degraded;
            Assert.Equal(allowed ? HttpStatusCode.Accepted : HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(allowed, await ledger.FindByKeyAsync(key, token) is not null);
        }

        using var other = await PostAsync(client, Submission("other", change: body => { body["providerId"] = "test.other"; body["operationId"] = "test.other-sample"; }));
        Assert.Equal(HttpStatusCode.Accepted, other.StatusCode);
        foreach (var name in capabilities)
        {
            using var response = await PostAsync(client, Submission(name, change: body => body["operationId"] = "test." + name));
            var allowed = name is "resume" or "reset" or "scenario" or "statistics";
            Assert.Equal(allowed ? HttpStatusCode.Accepted : HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
    }
}
