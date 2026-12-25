using System.Net;
using System.Net.Http.Json;
using Moav.Contracts.Serialization;
using Moav.Contracts.System;
using Moav.Provider.Abstractions;

namespace Moav.Gateway.Tests.Health;

public sealed class HealthTests
{
    [Fact]
    public async Task StandaloneHealthIsReportedWithoutSyntheticCounters()
    {
        await using var factory = new ProviderGatewayFactory();
        await factory.WaitUntilReadyAsync();
        using var client = factory.CreateClient();
        var token = TestContext.Current.CancellationToken;
        var health = await client.GetFromJsonAsync<SystemHealth>(new Uri("/api/v1/system/health", UriKind.Relative), MoavJson.Options, token);
        var source = Assert.Single(health!.Sources);
        Assert.Equal("demo.uav-a", source.ProviderId);
        Assert.Equal("connected", source.Connectivity);
        Assert.Equal("active", source.Activity);
        var diagnostics = await client.GetFromJsonAsync<SystemDiagnostics>(new Uri("/api/v1/system/diagnostics", UriKind.Relative), MoavJson.Options, token);
        Assert.Empty(diagnostics!.Sources);
    }

    [Fact]
    public async Task FaultIsLocalWhileCoreStaysReady()
    {
        var catalog = Fixtures.Catalog();
        var source = catalog.Sources.Single();
        var provider = new ScriptedProvider(catalog with
        {
            Sources = [source, source with { ProviderId = "test.other" }, source with { ProviderId = "test.third" }]
        });
        await using var factory = new ScriptedGatewayFactory(provider);
        await factory.WaitUntilReadyAsync();
        using var client = factory.CreateClient();
        var token = TestContext.Current.CancellationToken;
        var uri = new Uri("/api/v1/system/health", UriKind.Relative);
        var before = await client.GetFromJsonAsync<SystemHealth>(uri, MoavJson.Options, token);
        provider.Change("test.other", SourceConnectivity.Faulted);
        var after = await client.GetFromJsonAsync<SystemHealth>(uri, MoavJson.Options, token);
        Assert.Equal("healthy", before!.Status);
        Assert.Equal("degraded", after!.Status);
        Assert.Equal(3, after.Sources.Count);
        Assert.Equal(before.Sources[0], after.Sources[0]);
        Assert.Equal("faulted", after.Sources[1].Connectivity);
        Assert.Equal(before.Sources[2], after.Sources[2]);
        using var readiness = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), token);
        Assert.Equal(HttpStatusCode.OK, readiness.StatusCode);
        var status = await client.GetFromJsonAsync<ProviderStatus>(new Uri("/api/v1/system/provider", UriKind.Relative), MoavJson.Options, token);
        Assert.Equal(after.Sources, status!.Sources);
        var diagnostics = await client.GetFromJsonAsync<SystemDiagnostics>(new Uri("/api/v1/system/diagnostics", UriKind.Relative), MoavJson.Options, token);
        Assert.Equal(new OriginCounters("test.other", 9, 2, 7, 1, 3, 4), diagnostics!.Sources[1]);
    }
}
