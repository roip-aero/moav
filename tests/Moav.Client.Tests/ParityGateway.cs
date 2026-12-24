using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Client.Tests;

/// <summary>The shared <c>sdk-parity</c> fixture files.</summary>
internal static class Parity
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Fixtures", "sdk-parity", "v1");

    public static JsonNode Load(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(Root, name)))!;

    public static ProviderCatalog Catalog() =>
        JsonSerializer.Deserialize<ProviderCatalog>(File.ReadAllText(Path.Combine(Root, "catalog.json")), MoavJson.Options)!;

    public static IncomingReport Report(JsonNode node) => node.Deserialize<IncomingReport>(MoavJson.Options)!;

    /// <summary>The cases reports the gateway accepts, in file order.</summary>
    public static JsonNode[] Accepted(JsonNode cases) =>
        [.. cases["reports"]!.AsArray().Where(item => item!["rejection"] is null).Select(item => item!["report"]!)];
}

/// <summary>Reports are emitted by the test; nothing is produced on its own.</summary>
internal sealed class ScriptedSource(ProviderCatalog catalog) : IMetadataProvider, IReportSource, IProviderLifecycle
{
    private readonly Channel<IncomingReport> reports = Channel.CreateUnbounded<IncomingReport>();

    public void Emit(JsonNode report) => Assert.True(reports.Writer.TryWrite(Parity.Report(report)));

    public ValueTask<ProviderCatalog> LoadCatalogAsync(CancellationToken cancellationToken) => ValueTask.FromResult(catalog);

    public async IAsyncEnumerable<IncomingReport> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var report in reports.Reader.ReadAllAsync(cancellationToken))
        {
            yield return report;
        }
    }

    public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        reports.Writer.TryComplete();
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Implements the gateway's internal provider factory seam, which only its own tests can name, so the SDK can run
/// against the real gateway with the parity catalog.
/// </summary>
public class ProviderFactoryProxy : DispatchProxy
{
    internal object Source { get; set; } = null!;

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var composed = typeof(Program).Assembly.GetType("Moav.Gateway.Composition.ComposedProvider", throwOnError: true)!;
        return Activator.CreateInstance(composed, Source, Source, Source);
    }
}

/// <summary>The real gateway on a loopback port with the parity catalog.</summary>
internal sealed class ParityGateway(bool history = false, TimeProvider? clock = null) : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly string files = Directory.CreateTempSubdirectory("moav-parity-").FullName;
    private readonly ConnectionTracker connections = new();

    public ScriptedSource Source { get; } = new(Parity.Catalog());

    public Uri BaseAddress { get; private set; } = null!;

    public int Subscriptions => new GatewayProbe(Services).SubscriptionCount;

    public void AbortHubConnections() => connections.AbortAll();

    public CommunicationClient CreateSdkClient(HttpClient? http = null) => new(new CommunicationClientOptions { BaseAddress = BaseAddress }, http);

    public async ValueTask InitializeAsync()
    {
        UseKestrel(0);
        StartServer();
        var address = Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        BaseAddress = new Uri(address.Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal));
        using var http = new HttpClient { BaseAddress = BaseAddress };
        await Eventually.TrueAsync(
            async () =>
            {
                using var response = await http.GetAsync(new Uri("health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
                return response.IsSuccessStatusCode;
            },
            "gateway readiness",
            TimeSpan.FromSeconds(60));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", string.Empty);
        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Requests:Path"] = Path.Combine(files, "requests.db"),
            ["History:Enabled"] = history ? "true" : "false",
            ["History:Path"] = Path.Combine(files, "history.sqlite"),
            ["History:BatchSize"] = "1",
            ["Provider:Type"] = "SyntheticUavA",
        }));
        builder.ConfigureTestServices(services =>
        {
            var seam = typeof(Program).Assembly.GetType("Moav.Gateway.Composition.IProviderFactory", throwOnError: true)!;
            var factory = DispatchProxy.Create(seam, typeof(ProviderFactoryProxy));
            ((ProviderFactoryProxy)factory).Source = Source;
            services.AddSingleton(seam, factory);
            if (clock is not null)
            {
                services.AddSingleton(clock);
            }

            services.Configure<HubOptions>(hub => hub.AddFilter(connections));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        for (var attempt = 0; disposing && attempt < 20 && Directory.Exists(files); attempt++)
        {
            try
            {
                Directory.Delete(files, recursive: true);
            }
            catch (IOException)
            {
                SqliteConnection.ClearAllPools();
                Thread.Sleep(100);
            }
        }
    }
}
