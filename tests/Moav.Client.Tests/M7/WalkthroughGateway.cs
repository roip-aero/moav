using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Moav.Client.Tests.M7;

/// <summary>
/// The real gateway of one provider type on a loopback port, recording history. The databases live in a directory the test
/// owns, so a restarted gateway sees what an earlier one recorded.
/// </summary>
internal sealed class WalkthroughGateway : WebApplicationFactory<global::Program>
{
    public const int IntervalMs = 200;

    private readonly string providerType;
    private readonly string directory;

    private WalkthroughGateway(string providerType, string directory)
    {
        this.providerType = providerType;
        this.directory = directory;
        UseKestrel(0);
    }

    public Uri BaseAddress { get; private set; } = null!;

    public static async Task<WalkthroughGateway> StartAsync(string providerType, string directory)
    {
        var gateway = new WalkthroughGateway(providerType, directory);
        try
        {
            gateway.StartServer();
            var address = gateway.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            gateway.BaseAddress = new Uri(address.Replace("[::]", "127.0.0.1", StringComparison.Ordinal).TrimEnd('/') + "/");
            using var http = new HttpClient { BaseAddress = gateway.BaseAddress };
            await Eventually.TrueAsync(
                async () =>
                {
                    using var response = await http.GetAsync(new Uri("health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
                    return response.IsSuccessStatusCode;
                },
                "gateway readiness",
                TimeSpan.FromSeconds(90));
            return gateway;
        }
        catch
        {
            await gateway.DisposeAsync();
            throw;
        }
    }

    public async Task<CommunicationClient> ConnectAsync()
    {
        var client = new CommunicationClient(new CommunicationClientOptions { BaseAddress = BaseAddress, ApplicationId = "m7-walkthrough" });
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        return client;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        // Pooled history connections keep the file open on Windows.
        SqliteConnection.ClearAllPools();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", string.Empty);
        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["Provider:Type"] = providerType,
                ["Provider:Seed"] = "17",
                ["Provider:IntervalMs"] = IntervalMs.ToString(CultureInfo.InvariantCulture),
                ["History:Enabled"] = "true",
                ["History:Path"] = Path.Combine(directory, "history.sqlite"),
                ["Requests:Path"] = Path.Combine(directory, "requests.db"),
            };
            if (providerType == "SyntheticUavA")
            {
                // Standalone A offers its simulation controls with the dataset the combined adapter runs.
                settings["Provider:Dataset"] = "Simulation";
            }

            configuration.AddInMemoryCollection(settings);
        });
    }
}
