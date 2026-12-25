using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moav.Client;
using Moav.Contracts.Requests;
using Moav.Examples.Bff.Downstream;
using Moav.Examples.Bff.Hosting;
using Moav.Examples.Bff.Tests.Hosting;

namespace Moav.Examples.Bff.Tests.M7;

/// <summary>
/// The three-source walkthrough through the reference BFF with two downstream consumers, against the real combined gateway,
/// then against each standalone configuration. The BFF offers opaque stream IDs; the test picks them by what they describe.
/// </summary>
public sealed class BffWalkthroughTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly string directory = Directory.CreateTempSubdirectory("moav-bff-m7-").FullName;
    private readonly GatewayObservations observations = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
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

    [Fact]
    public async Task Two_consumers_over_three_sources_survive_an_interruption_and_each_other_leaving()
    {
        var gateway = await Gateway.StartAsync("Demo", directory, observations);
        try
        {
            var port = gateway.BaseAddress.Port;
            await using var bff = await StartBffAsync(gateway.BaseAddress);
            using var http = new HttpClient { BaseAddress = new Uri(bff.Urls.First() + "/") };

            var streams = await ComparableStreamsAsync(http);
            Assert.Equal(3, streams.Count);
            var a = streams.Single(s => s.Source == "Synthetic UAV A").Stream;
            var b = streams.Single(s => s.Source == "Synthetic UAV B").Stream;
            var station = streams.Single(s => s.Source.Contains("station", StringComparison.OrdinalIgnoreCase)).Stream;

            await using var first = await Consumer.ConnectAsync(http, [a, b, station]);
            await using var second = await Consumer.ConnectAsync(http, [station, b, a]);
            await first.WaitForAsync([a, b, station], 2);
            await second.WaitForAsync([a, b, station], 2);
            Assert.Equal(1, observations.Registrations);

            // Interrupt B at the gateway: both consumers lose only B.
            await using var control = new CommunicationClient(
                new CommunicationClientOptions { BaseAddress = gateway.BaseAddress, ApplicationId = "m7-operator" });
            await ScenarioAsync(control, "Synthetic UAV B", "interrupted");
            await Poll.UntilAsync(
                async () => (await CurrentAsync(http, b)).Quality == ReadingQuality.Stale, "B to become stale");
            var last = (await CurrentAsync(http, b)).ReceivedTime;
            foreach (var consumer in new[] { first, second })
            {
                await consumer.WaitForAsync([a, station], 10);
                Assert.True(consumer.Latest(b)!.ReceivedTime <= last);
            }

            Assert.Equal(ReadingQuality.Good, (await CurrentAsync(http, a)).Quality);
            Assert.Equal(ReadingQuality.Good, (await CurrentAsync(http, station)).Quality);

            await ScenarioAsync(control, "Synthetic UAV B", "normal");
            await first.WaitForAsync([b], 3);
            await second.WaitForAsync([b], 3);
            Assert.True(first.Latest(b)!.ReceivedTime > last.AddSeconds(3));

            // Cancelling one consumer leaves the other live on all three sources.
            await first.DisposeAsync();
            var left = DateTimeOffset.UtcNow;
            await second.WaitForAsync([a, b, station], 5);
            Assert.All(new[] { a, b, station }, stream => Assert.True(second.Latest(stream)!.ReceivedTime > left));
            Assert.Equal(1, observations.Registrations);

            // A station scenario reaches the station's readings only.
            await ScenarioAsync(control, "Synthetic ground station", "out-of-range");
            await Poll.UntilAsync(
                async () =>
                {
                    await second.WaitForAsync([station], 1);
                    return second.Latest(station)!.OutsideExpectedRange;
                },
                "the station scenario");
            await second.WaitForAsync([a, b], 3);
            Assert.All(second.All.Where(r => r.Stream != station), r =>
            {
                Assert.False(r.OutsideExpectedRange);
                Assert.NotEqual(9999, r.Value!.Value.GetInt32());
            });

            await second.DisposeAsync();
            await Poll.UntilAsync(() => observations.Registrations == 0, "upstream release");
            await Poll.UntilAsync(
                async () => (await GetAsync<ReadingDto[]>(http, $"api/records?gateway=primary&stream={b}")).Length > 0,
                "local records of B");

            // Restart in each standalone configuration on the same address, with the application unchanged.
            foreach (var (type, source, stream) in new[]
            {
                ("SyntheticUavA", "Synthetic UAV A", a),
                ("SyntheticUavB", "Synthetic UAV B", b),
                ("GroundStation", streams.Single(s => s.Stream == station).Source, station),
            })
            {
                await gateway.DisposeAsync();
                gateway = await Gateway.StartAsync(type, directory, observations, port);
                await Poll.UntilAsync(
                    async () =>
                    {
                        using var response = await http.GetAsync(new Uri("api/gateways/primary/streams", UriKind.Relative), Ct);
                        return response.IsSuccessStatusCode
                            && (await response.Content.ReadFromJsonAsync<StreamDto[]>(Json, Ct))!.All(s => s.Source == source);
                    },
                    $"the streams of {type}");
                await Poll.UntilAsync(
                    async () => (await GetAsync<GatewayStatusDto[]>(http, "api/status"))[0].State == UpstreamState.Live,
                    "the live connection");
                Assert.Equal(stream, Assert.Single(await ComparableStreamsAsync(http)).Stream);
                await using var consumer = await Consumer.ConnectAsync(http, [stream]);
                await consumer.WaitForAsync([stream], 2);
            }

            // What was collected from the combined gateway is still there, under the same opaque stream.
            Assert.NotEmpty(await GetAsync<ReadingDto[]>(http, $"api/records?gateway=primary&stream={b}&limit=1"));
        }
        finally
        {
            await gateway.DisposeAsync();
        }
    }

    private static async Task<IReadOnlyList<StreamDto>> ComparableStreamsAsync(HttpClient http) =>
        [.. (await GetAsync<StreamDto[]>(http, "api/gateways/primary/streams"))
            .Where(s => s.Unit == "count").GroupBy(s => s.Source).Select(g => g.First())];

    private static async Task<ReadingDto> CurrentAsync(HttpClient http, string stream) =>
        Assert.Single((await GetAsync<ReadingsDto>(http, $"api/gateways/primary/current?stream={stream}")).Readings);

    private static async Task<T> GetAsync<T>(HttpClient http, string path) => (await http.GetFromJsonAsync<T>(path, Json, Ct))!;

    private static async Task ScenarioAsync(ICommunicationClient client, string displayName, string scenario)
    {
        var catalog = await client.GetCatalogAsync(cancellationToken: Ct);
        var providerId = catalog.Sources.Single(s => s.DisplayName.Equals(displayName, StringComparison.OrdinalIgnoreCase)).ProviderId;
        var operation = (await client.GetOperationsAsync(providerId, 100, cancellationToken: Ct)).Items
            .Single(o => o.Capabilities.Contains("simulation.scenario"));
        var result = await client.ExecuteAsync(
            new SubmitRequest(providerId, operation.Id, operation.Version, Guid.NewGuid().ToString("N"),
                JsonSerializer.SerializeToElement(new { scenario })),
            Ct);
        Assert.Equal(RequestStatus.Succeeded, result.Status);
    }

    private async Task<WebApplication> StartBffAsync(Uri gateway)
    {
        var app = BffHost.Build(
        [
            "--urls=http://127.0.0.1:0",
            "--environment=Production",
            $"--contentRoot={directory}",
            "--Bff:Gateways:0:Name=primary",
            $"--Bff:Gateways:0:BaseAddress={gateway}",
            "--Bff:DatabasePath=bff.db",
            "--Bff:CollectIntervalMs=200",
            "--Bff:RetryDelayMs=100",
        ]);
        await app.StartAsync(Ct);
        var link = app.Services.GetRequiredService<GatewayLink>();
        await Poll.UntilAsync(() => link.IsConnected, "the BFF to connect");
        return app;
    }

    /// <summary>The real gateway of one provider type on a loopback port, recording history.</summary>
    private sealed class Gateway : WebApplicationFactory<global::Program>
    {
        private readonly string type;
        private readonly string directory;
        private readonly GatewayObservations observations;

        private Gateway(string type, string directory, GatewayObservations observations, int port)
        {
            this.type = type;
            this.directory = directory;
            this.observations = observations;
            UseKestrel(port);
        }

        public Uri BaseAddress { get; private set; } = null!;

        public static async Task<Gateway> StartAsync(
            string type, string directory, GatewayObservations observations, int port = 0)
        {
            var gateway = new Gateway(type, directory, observations, port);
            gateway.StartServer();
            var address = gateway.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            gateway.BaseAddress = new Uri(address.Replace("[::]", "127.0.0.1", StringComparison.Ordinal).TrimEnd('/') + "/");
            using var http = new HttpClient { BaseAddress = gateway.BaseAddress };
            await Poll.UntilAsync(
                async () => (await http.GetAsync(new Uri("health/ready", UriKind.Relative), Ct)).IsSuccessStatusCode,
                "gateway readiness");
            return gateway;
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
                    ["Provider:Type"] = type,
                    ["Provider:Seed"] = "17",
                    ["Provider:IntervalMs"] = 200.ToString(CultureInfo.InvariantCulture),
                    ["History:Enabled"] = "true",
                    ["History:Path"] = Path.Combine(directory, "history.sqlite"),
                    ["Requests:Path"] = Path.Combine(directory, "requests.db"),
                };
                if (type == "SyntheticUavA")
                {
                    settings["Provider:Dataset"] = "Simulation";
                }

                configuration.AddInMemoryCollection(settings);
            });
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(TimeProvider.System);
                services.Configure<HubOptions>(hub => hub.AddFilter(observations));
            });
        }
    }

    /// <summary>One downstream consumer, reading its server-sent events until disposed.</summary>
    private sealed class Consumer : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        private readonly ConcurrentQueue<ReadingDto> readings = new();
        private HttpResponseMessage? response;
        private Task reading = Task.CompletedTask;

        public IReadOnlyCollection<ReadingDto> All => readings.ToArray();

        public static async Task<Consumer> ConnectAsync(HttpClient http, IReadOnlyList<string> streams)
        {
            var consumer = new Consumer();
            var query = string.Join('&', streams.Select(stream => "stream=" + stream));
            consumer.response = await http.GetAsync(
                new Uri("api/gateways/primary/live?" + query, UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, Ct);
            consumer.response.EnsureSuccessStatusCode();
            consumer.reading = consumer.ReadAsync(await consumer.response.Content.ReadAsStreamAsync(Ct));
            return consumer;
        }

        public ReadingDto? Latest(string stream) => readings.LastOrDefault(r => r.Stream == stream);

        /// <summary>Waits for further readings of every given stream.</summary>
        public async Task WaitForAsync(IReadOnlyList<string> streams, int more)
        {
            var before = streams.ToDictionary(s => s, s => readings.Count(r => r.Stream == s));
            await Poll.UntilAsync(
                () => streams.All(s => readings.Count(r => r.Stream == s) >= before[s] + more), "further readings");
        }

        public async ValueTask DisposeAsync()
        {
            if (response is null)
            {
                return;
            }

            await stop.CancelAsync();
            await reading;
            response.Dispose();
            response = null;
            stop.Dispose();
        }

        private async Task ReadAsync(Stream body)
        {
            try
            {
                await foreach (var item in SseParser.Create(body).EnumerateAsync(stop.Token))
                {
                    if (item.EventType == "readings")
                    {
                        foreach (var value in JsonSerializer.Deserialize<ReadingsDto>(item.Data, Json)!.Readings)
                        {
                            readings.Enqueue(value);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }
    }
}
