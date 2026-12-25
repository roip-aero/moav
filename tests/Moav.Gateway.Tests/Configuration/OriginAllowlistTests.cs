using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Moav.Contracts.Identity;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;

namespace Moav.Gateway.Tests.Configuration;

/// <summary>The browser origin allowlist over real Kestrel connections (operations.md "Development modes").</summary>
public sealed class OriginAllowlistTests : IAsyncLifetime
{
    private const string Configured = "https://console.example.test:8443";
    private const string Negotiate = HubNames.Route + "/negotiate?negotiateVersion=1";

    private readonly ScriptedGatewayFactory factory = new(new ScriptedProvider(Fixtures.Catalog()), new()
    {
        ["Gateway:AllowedOrigins:0"] = Configured,
    });

    private Uri address = null!;
    private HttpClient client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        factory.UseKestrel(0);
        factory.StartServer();
        client = factory.CreateClient();
        address = client.BaseAddress!;
        await factory.WaitUntilReadyAsync();
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await factory.DisposeAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://localhost")]
    [InlineData("http://localhost:5173")]
    [InlineData("https://LOCALHOST:7001")]
    [InlineData("http://127.0.0.1:49152")]
    [InlineData("http://127.8.9.10:80")]
    [InlineData("http://[::1]:3000")]
    [InlineData(Configured)]
    [InlineData("HTTPS://Console.Example.Test:8443")]
    public async Task Accepted_origins_reach_rest_negotiate_and_the_websocket(string? origin)
    {
        using var rest = await SendAsync(HttpMethod.Get, "/api/v1/catalog", origin);
        Assert.Equal(HttpStatusCode.OK, rest.StatusCode);
        using var negotiate = await SendAsync(HttpMethod.Post, Negotiate, origin);
        Assert.Equal(HttpStatusCode.OK, negotiate.StatusCode);

        using var socket = await ConnectAsync(origin);
        Assert.Equal(WebSocketState.Open, socket.State);
        // The SignalR JSON handshake proves the upgraded connection is served by the hub.
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, Ct);
        var buffer = new byte[256];
        var reply = await socket.ReceiveAsync(buffer, Ct);
        Assert.Equal("{}\u001e", Encoding.UTF8.GetString(buffer, 0, reply.Count));
    }

    [Theory]
    [InlineData("http://example.test")]
    [InlineData("http://localhost.example.test")]
    [InlineData("http://127.0.0.1.example.test")]
    [InlineData("http://192.168.1.20:5173")]
    [InlineData("http://console.example.test:8443")]
    [InlineData("https://console.example.test")]
    [InlineData("https://console.example.test:8443/")]
    [InlineData("http://user@localhost")]
    [InlineData("file://localhost")]
    [InlineData("null")]
    public async Task Other_origins_are_forbidden_on_rest_negotiate_and_the_websocket(string origin)
    {
        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, "/api/v1/catalog"),
            (HttpMethod.Get, "/API/V1/system/info"),
            (HttpMethod.Post, "/api/v1/current/signals/query"),
            (HttpMethod.Post, Negotiate),
        })
        {
            using var response = await SendAsync(method, path, origin);
            await Problems.AssertAsync(response, HttpStatusCode.Forbidden, "ORIGIN_NOT_ALLOWED");
        }

        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Origin", origin);
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(SocketAddress(), Ct));
        Assert.Equal(HttpStatusCode.Forbidden, socket.HttpStatusCode);
        Assert.Equal(0, factory.Dispatcher.ConnectionCount);
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task Health_probes_ignore_the_origin(string path)
    {
        using var response = await SendAsync(HttpMethod.Get, path, "http://example.test");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(HttpTransportType.WebSockets)]
    [InlineData(HttpTransportType.LongPolling)]
    public async Task A_hub_client_with_the_configured_origin_subscribes(HttpTransportType transport)
    {
        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(address, HubNames.Route), options =>
            {
                options.Transports = transport;
                options.Headers["Origin"] = Configured;
            })
            .AddJsonProtocol(options => MoavJson.Configure(options.PayloadSerializerOptions))
            .Build();
        await connection.StartAsync(Ct);

        var ack = await connection.InvokeAsync<SubscriptionAck>(HubNames.SubscribeSignals,
            new SubscribeSignalsRequest("s", [new StreamKey("demo.uav-a", "unit-a", "a.level")], IncludeSnapshot: false), Ct);

        Assert.True(ack.Accepted);
    }

    private Uri SocketAddress() => new UriBuilder(new Uri(address, HubNames.Route)) { Scheme = "ws" }.Uri;

    private async Task<ClientWebSocket> ConnectAsync(string? origin)
    {
        var socket = new ClientWebSocket();
        if (origin is not null)
        {
            socket.Options.SetRequestHeader("Origin", origin);
        }

        await socket.ConnectAsync(SocketAddress(), Ct);
        return socket;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? origin)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        return await client.SendAsync(request, Ct);
    }
}
