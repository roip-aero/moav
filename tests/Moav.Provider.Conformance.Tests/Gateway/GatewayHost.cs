using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moav.Client;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;
using Moav.Contracts.Requests;
using Moav.Contracts.System;
using Moav.Provider.Conformance.Tests.Harness;

namespace Moav.Provider.Conformance.Tests.Gateway;

/// <summary>
/// The real gateway with its real synthetic providers and recorded history on a loopback port, on a manual clock. Read and
/// controlled through the public SDK only.
/// </summary>
internal sealed class GatewayHost : WebApplicationFactory<global::Program>
{
    /// <summary>Upper bound of any single wait, including catalog compilation at start-up.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(90);

    private readonly string directory = Directory.CreateTempSubdirectory("moav-anomaly-").FullName;
    private readonly IReadOnlyDictionary<string, string?> settings;
    private int requests;

    private GatewayHost(IReadOnlyDictionary<string, string?> settings)
    {
        this.settings = settings;
        UseKestrel(0);
    }

    public FakeTimeProvider Clock { get; } = new(Sources.Epoch);

    public ConcurrentQueue<string> Warnings { get; } = new();

    public CommunicationClient Client { get; private set; } = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static async Task<GatewayHost> StartAsync(IReadOnlyDictionary<string, string?> settings)
    {
        var host = new GatewayHost(settings);
        try
        {
            host.StartServer();
            var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var root = new Uri(address.Replace("[::]", "127.0.0.1", StringComparison.Ordinal).TrimEnd('/') + "/");
            using var http = new HttpClient { BaseAddress = root };
            await UntilAsync(
                async () =>
                {
                    using var response = await http.GetAsync(new Uri("health/ready", UriKind.Relative), Token);
                    return response.IsSuccessStatusCode;
                },
                "gateway readiness");
            host.Client = new CommunicationClient(new CommunicationClientOptions { BaseAddress = root, ApplicationId = "anomaly-tests" });
            await host.Client.ConnectAsync(Token);
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    public static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (!await condition())
        {
            Assert.True(TimeProvider.System.GetElapsedTime(started) < HangGuard, $"Timed out waiting for {what}.");
            await Task.Delay(20, Token);
        }
    }

    /// <summary>Submits one simulation operation and requires it to succeed.</summary>
    public async Task ControlAsync(string providerId, string operationId, object? input = null)
    {
        var result = await Client.ExecuteAsync(
            new SubmitRequest(providerId, operationId, 1, $"anomaly-{Interlocked.Increment(ref requests)}",
                JsonSerializer.SerializeToElement(input ?? new { })),
            Token);
        Assert.Equal(RequestStatus.Succeeded, result.Status);
    }

    public async Task<OriginCounters> CountsAsync(string providerId) =>
        (await Client.GetSystemDiagnosticsAsync(Token)).Sources.Single(s => s.ProviderId == providerId);

    public async Task<GatewayCounters> GatewayCountsAsync() => (await Client.GetSystemDiagnosticsAsync(Token)).Gateway;

    public async Task<OriginHealth> HealthAsync(string providerId) =>
        (await Client.GetSystemHealthAsync(Token)).Sources.Single(s => s.ProviderId == providerId);

    public async Task<CurrentSignalState> CurrentAsync(StreamKey stream) =>
        Assert.Single((await Client.QueryCurrentSignalsAsync([stream], Token)).Items);

    /// <summary>Waits until exactly this many reports of a stream are recorded, and returns them in commit order.</summary>
    public async Task<IReadOnlyList<ReportObservation>> RecordedAsync(ReportKey stream, int count)
    {
        ReportObservation[] found = [];
        await UntilAsync(
            async () =>
            {
                var page = await Client.QueryReportHistoryAsync(
                    new([stream], Utc(Sources.Epoch.AddHours(-1)), Utc(Sources.Epoch.AddHours(1)), TimeBasis.Received), Token);
                found = [.. Assert.Single(page.Items).Items.Select(i => i.Observation).OrderBy(o => o.IngestionSequence)];
                return found.Length >= count;
            },
            $"{count} recorded reports of {stream.ProviderId}");
        Assert.Equal(count, found.Length);
        return found;
    }

    public override async ValueTask DisposeAsync()
    {
        if (Client is not null)
        {
            await Client.DisposeAsync();
        }

        await base.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // A stopped host can hold a file a moment longer; a leftover temporary directory fails no test.
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", string.Empty);
        builder.UseEnvironment("Production");
        builder.ConfigureAppConfiguration((_, configuration) => configuration
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["History:Enabled"] = "true",
                ["History:Path"] = Path.Combine(directory, "history.sqlite"),
                ["History:BatchSize"] = 1.ToString(CultureInfo.InvariantCulture),
                ["Requests:Path"] = Path.Combine(directory, "requests.db"),
            })
            .AddInMemoryCollection(settings));
        builder.ConfigureLogging(logging => logging.AddProvider(new Capture(Warnings)));
        builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(Clock));
    }

    private static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private sealed class Capture(ConcurrentQueue<string> warnings) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                warnings.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
