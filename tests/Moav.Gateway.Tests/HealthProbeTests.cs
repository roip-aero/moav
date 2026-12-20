using System.Net;
using System.Text.Json;

namespace Moav.Gateway.Tests;

public sealed class HealthProbeTests(GatewayFactory factory) : IClassFixture<GatewayFactory>
{
    [Fact]
    public async Task Live_probe_reports_healthy_process()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var body = await ReadJsonAsync(response);
        Assert.Equal("Healthy", body.RootElement.GetProperty("status").GetString());
        var entries = body.RootElement.GetProperty("entries");
        Assert.True(entries.TryGetProperty("self", out _));
        Assert.False(entries.TryGetProperty("provider", out _), "Liveness must not depend on data services.");
    }

    [Fact]
    public async Task Ready_probe_reports_missing_provider_as_unavailable()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var body = await ReadJsonAsync(response);
        Assert.Equal("Unhealthy", body.RootElement.GetProperty("status").GetString());
        var provider = body.RootElement.GetProperty("entries").GetProperty("provider");
        Assert.Equal("Unhealthy", provider.GetProperty("status").GetString());
        Assert.Equal("no provider configured", provider.GetProperty("description").GetString());
        Assert.Equal("Healthy", body.RootElement.GetProperty("entries").GetProperty("self").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task Probes_are_not_cached_and_omit_exception_details(string path)
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.True(response.Headers.CacheControl?.NoStore ?? false, "Probe responses must not be cached.");
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("exception", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("stackTrace", text, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
    }
}
