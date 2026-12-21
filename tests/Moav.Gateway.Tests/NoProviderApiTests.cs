using System.Net;
using Moav.Contracts.Subscriptions;

namespace Moav.Gateway.Tests;

/// <summary>With no provider configured the gateway keeps M0 behavior: only the host probes are exposed.</summary>
public sealed class NoProviderApiTests(GatewayFactory factory) : IClassFixture<GatewayFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/api/v1/system/info")]
    [InlineData("/api/v1/catalog")]
    [InlineData("/api/v1/signals")]
    [InlineData("/api/v1/entities/unit-a?providerId=demo.uav-a")]
    public async Task Rest_api_is_not_mapped(string path)
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Current_query_is_not_mapped()
    {
        using var client = factory.CreateClient();
        using var content = new StringContent("{\"streams\":[]}", System.Text.Encoding.UTF8, "application/json");

        using var response = await client.PostAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), content, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Hub_negotiate_endpoint_is_not_mapped()
    {
        using var client = factory.CreateClient();

        using var response = await client.PostAsync(new Uri(HubNames.Route + "/negotiate?negotiateVersion=1", UriKind.Relative), null, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/health/live", HttpStatusCode.OK)]
    [InlineData("/health/ready", HttpStatusCode.ServiceUnavailable)]
    public async Task Host_probes_remain(string path, HttpStatusCode expected)
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(expected, response.StatusCode);
    }
}
