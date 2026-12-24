using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moav.Contracts.Serialization;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Hubs;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Tests;

/// <summary>
/// Hosts the gateway in memory with synthetic provider A producing every <see cref="IntervalMs"/> on real time.
/// Fixture names are allowed here; the gateway itself only discovers them from the catalog.
/// </summary>
public class ProviderGatewayFactory : WebApplicationFactory<Program>
{
    /// <summary>Production period of the synthetic provider.</summary>
    public const int IntervalMs = 50;

    /// <summary>Upper bound for any single wait in these tests.</summary>
    public static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Upper bound for startup. The first host that loads a catalog compiles its schemas under a process-wide lock, and
    /// every host starting meanwhile waits for that too, which outlasts <see cref="HangGuard"/> on a loaded machine.
    /// </summary>
    public static readonly TimeSpan StartupGuard = TimeSpan.FromSeconds(60);

    private readonly Dictionary<string, string?> settings;
    private readonly HostFiles files = new();

    public ProviderGatewayFactory()
        : this([])
    {
    }

    protected ProviderGatewayFactory(Dictionary<string, string?> overrides)
    {
        settings = files.Settings();
        settings["History:Enabled"] = "false";
        settings["Provider:Type"] = "SyntheticUavA";
        settings["Provider:IntervalMs"] = IntervalMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        settings["Provider:Seed"] = "7";
        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }
    }

    internal GatewayRuntime Runtime => Services.GetRequiredService<GatewayRuntime>();

    internal SubscriptionDispatcher Dispatcher => Services.GetRequiredService<SubscriptionDispatcher>();

    /// <summary>Waits until <c>/health/ready</c> returns 200: catalog validated and provider started.</summary>
    public async Task WaitUntilReadyAsync()
    {
        using var client = CreateClient();
        await Eventually.TrueAsync(async () =>
        {
            using var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
            return response.StatusCode == HttpStatusCode.OK;
        }, "gateway readiness", StartupGuard);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            files.Dispose();
        }
    }

    /// <summary>Creates a hub connection over the in-memory server's WebSocket transport using the Moav wire contract.</summary>
    public HubConnection CreateHubConnection()
    {
        var server = Server;
        return new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, HubNames.Route), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
                options.WebSocketFactory = async (context, cancellationToken) =>
                    await server.CreateWebSocketClient().ConnectAsync(context.Uri, cancellationToken);
            })
            .AddJsonProtocol(options => MoavJson.Configure(options.PayloadSerializerOptions))
            .Build();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", string.Empty);
        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
        builder.ConfigureServices(services => services.TryAddSingleton(TimeProvider.System));
    }
}
