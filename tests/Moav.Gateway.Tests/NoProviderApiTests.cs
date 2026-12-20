using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Moav.Contracts.Errors;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Contracts.System;

namespace Moav.Gateway.Tests;

/// <summary>With no provider configured the gateway keeps M0 behavior and reports data services as unavailable.</summary>
public sealed class NoProviderApiTests(GatewayFactory factory) : IClassFixture<GatewayFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task System_info_works_without_a_provider()
    {
        using var client = factory.CreateClient();

        var info = await client.GetFromJsonAsync<SystemInfo>(new Uri("/api/v1/system/info", UriKind.Relative), MoavJson.Options, Ct);

        Assert.NotNull(info);
        Assert.Matches("^gw-[0-9a-f]{12}$", info.GatewaySessionId);
        Assert.Null(info.AdapterInstanceId);
        Assert.Null(info.CatalogRevision);
        Assert.Empty(info.ProviderIds);
        Assert.Empty(info.Features);
    }

    [Theory]
    [InlineData("/api/v1/catalog")]
    [InlineData("/api/v1/signals")]
    [InlineData("/api/v1/reports")]
    [InlineData("/api/v1/entities")]
    [InlineData("/api/v1/signals/a.level")]
    [InlineData("/api/v1/entities/unit-a?providerId=demo.uav-a")]
    public async Task Data_endpoints_report_the_provider_as_unavailable(string path)
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        await Problems.AssertAsync(response, HttpStatusCode.ServiceUnavailable, ErrorCodes.ProviderUnavailable);
    }

    [Fact]
    public async Task Current_query_reports_the_provider_as_unavailable()
    {
        using var client = factory.CreateClient();
        var query = new CurrentSignalsQuery([new StreamKey("demo.uav-a", "unit-a", "a.level")]);

        using var response = await client.PostAsJsonAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative), query, MoavJson.Options, Ct);

        await Problems.AssertAsync(response, HttpStatusCode.ServiceUnavailable, ErrorCodes.ProviderUnavailable);
    }

    [Fact]
    public async Task Hub_subscription_reports_the_provider_as_unavailable()
    {
        var server = factory.Server;
        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, HubNames.Route), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
            })
            .AddJsonProtocol(options => MoavJson.Configure(options.PayloadSerializerOptions))
            .Build();
        await connection.StartAsync(Ct);

        var request = new SubscribeSignalsRequest("s1", [new StreamKey("demo.uav-a", "unit-a", "a.level")]);
        var error = await Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals, request, Ct));

        Assert.Contains(ErrorCodes.ProviderUnavailable + ":", error.Message, StringComparison.Ordinal);
        Assert.False(await connection.InvokeAsync<bool>(HubNames.Unsubscribe, "s1", Ct));
    }
}
