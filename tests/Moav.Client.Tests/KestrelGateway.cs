using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Moav.Client.Tests;

/// <summary>
/// The real gateway with synthetic provider A, listening on a dynamic loopback port (Kestrel), so the SDK runs with its own
/// HttpClient and SignalR WebSocket transport. Fixture names are allowed in tests; the SDK only discovers them.
/// </summary>
public sealed class KestrelGateway : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>Production period of the synthetic provider.</summary>
    public const int IntervalMs = 50;

    /// <summary>Upper bound for any single wait.</summary>
    public static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    public KestrelGateway() => UseKestrel(0);

    /// <summary>Root address of the listening gateway, e.g. <c>http://127.0.0.1:54321/</c>.</summary>
    public Uri BaseAddress { get; private set; } = null!;

    /// <summary>Registry counters of the running gateway.</summary>
    public GatewayProbe Probe { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        StartServer();
        var addresses = Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        var address = addresses.First().Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal);
        BaseAddress = new Uri(address.EndsWith('/') ? address : address + "/");
        Probe = new GatewayProbe(Services);

        // Ready: catalog validated and provider started.
        using var http = new HttpClient { BaseAddress = BaseAddress };
        await Eventually.TrueAsync(
            async () =>
            {
                using var response = await http.GetAsync(new Uri("health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
                return response.IsSuccessStatusCode;
            },
            "gateway readiness");
    }

    public CommunicationClientOptions Options(Action<CommunicationClientOptions>? configure = null)
    {
        var options = new CommunicationClientOptions { BaseAddress = BaseAddress, ApplicationId = "client-tests" };
        configure?.Invoke(options);
        return options;
    }

    public CommunicationClient CreateSdkClient(Action<CommunicationClientOptions>? configure = null) => new(Options(configure));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", string.Empty);
        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provider:Type"] = "SyntheticUavA",
            ["Provider:IntervalMs"] = IntervalMs.ToString(CultureInfo.InvariantCulture),
            ["Provider:Seed"] = "7",
        }));
        builder.ConfigureServices(services => services.TryAddSingleton(TimeProvider.System));
    }
}
