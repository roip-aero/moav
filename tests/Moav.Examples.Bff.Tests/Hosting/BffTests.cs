using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moav.Client;
using Moav.Contracts.Errors;
using Moav.Examples.Bff.Downstream;
using Moav.Examples.Bff.Hosting;

namespace Moav.Examples.Bff.Tests.Hosting;

/// <summary>The hosted BFF against the real gateway, both on Kestrel.</summary>
public sealed class BffTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly string directory = Directory.CreateTempSubdirectory("moav-bff-host-").FullName;
    private readonly GatewayObservations observations = new();
    private readonly CapturedLogs logs = new();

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
    public async Task Two_consumers_share_one_upstream_registration_and_collection_needs_neither()
    {
        using var gateway = await StartGatewayAsync("history.db");
        await using var bff = await StartBffAsync(gateway.BaseAddress);
        using var http = Http(bff);
        var streams = await NumericStreamsAsync(http);

        // Collection runs with nobody connected and registers no live interest.
        await Poll.UntilAsync(async () => await RecordCountAsync(http) > 0, "background records");
        Assert.Equal(0, observations.Subscribes);

        var first = await Consumer.ConnectAsync(http, [streams[0], streams[1]]);
        var reading = await first.NextReadingAsync();
        // A late, differently ordered but equivalent interest joins the same upstream.
        await Task.Delay(500, Ct);
        var second = await Consumer.ConnectAsync(http, [streams[1], streams[0]]);
        var other = await second.NextReadingAsync();

        foreach (var received in new[] { reading, other })
        {
            var stream = streams.Single(s => s.Stream == received.Stream);
            Assert.Equal(stream.Unit, received.Unit);
            Assert.NotNull(received.SourceTime);
            Assert.Equal(JsonValueKind.Number, received.Value!.Value.ValueKind);
        }

        Assert.Equal(1, observations.Subscribes);
        Assert.Equal(1, observations.Registrations);
        Assert.Equal(1, observations.Connections);
        var client = bff.Services.GetRequiredKeyedService<ICommunicationClient>("primary");
        Assert.Same(client, bff.Services.GetRequiredService<GatewayLink>().Client);

        await first.DisposeAsync();
        var seen = (await second.NextReadingAsync()).ReceivedTime;
        await Poll.UntilAsync(async () => (await second.NextReadingAsync()).ReceivedTime > seen.AddSeconds(1), "later readings");
        Assert.Equal(1, observations.Registrations);

        await second.DisposeAsync();
        await Poll.UntilAsync(() => observations.Registrations == 0, "upstream release");

        var count = await RecordCountAsync(http);
        await Poll.UntilAsync(async () => await RecordCountAsync(http) > count, "collection after the consumers left");
        // A receipt can still be in flight when the recorder checkpoints the requested interval.
        await Poll.UntilAsync(
            async () => Assert.Single(await GetAsync<CollectionDto[]>(http, "api/collection")).Coverage == CollectionCoverage.Complete,
            "verified receipt coverage");
        var record = Assert.Single(await GetAsync<ReadingDto[]>(http, $"api/records?gateway=primary&stream={streams[0].Stream}&limit=1"));
        Assert.Equal(streams[0].Unit, record.Unit);
    }

    [Fact]
    public async Task An_interrupted_gateway_leaves_local_reads_and_restores_interests()
    {
        var gateway = await StartGatewayAsync("history.db");
        var port = gateway.BaseAddress.Port;
        await using var bff = await StartBffAsync(gateway.BaseAddress);
        using var http = Http(bff);
        var streams = await NumericStreamsAsync(http);
        await using var consumer = await Consumer.ConnectAsync(http, [streams[0]]);
        await consumer.NextReadingAsync();
        await Poll.UntilAsync(async () => await RecordCountAsync(http) > 0, "records");

        await gateway.DisposeAsync();
        await consumer.NextStateAsync(UpstreamState.Stale);
        await Poll.UntilAsync(async () => await UpstreamAsync(http) == UpstreamState.Stale, "stale status");
        var stored = await RecordCountAsync(http);
        Assert.NotEmpty(await GetAsync<ReadingDto[]>(http, "api/records?gateway=primary"));
        using (var refused = await http.GetAsync(new Uri($"api/gateways/primary/live?stream={streams[0].Stream}", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        }

        var restarted = DateTimeOffset.UtcNow;
        using var again = await StartGatewayAsync("history.db", port);
        await consumer.NextStateAsync(UpstreamState.Live);
        await Poll.UntilAsync(async () => (await consumer.NextReadingAsync()).ReceivedTime > restarted, "readings after restart");
        await Poll.UntilAsync(async () => await UpstreamAsync(http) == UpstreamState.Live, "live status");
        Assert.Equal(1, observations.Registrations);
        await Poll.UntilAsync(async () => await RecordCountAsync(http) > stored, "collection resumed");
    }

    [Fact]
    public async Task A_reconnect_attempt_that_is_never_answered_does_not_strand_the_gateway_link()
    {
        var gateway = await StartGatewayAsync("history.db");
        var port = gateway.BaseAddress.Port;
        // Shorter than the default so the test need not sit out the SDK's longest backoff.
        await using var bff = await StartBffAsync(gateway.BaseAddress, "--Bff:ReconnectStallMs=2000");
        using var http = Http(bff);
        var streams = await NumericStreamsAsync(http);
        await using var consumer = await Consumer.ConnectAsync(http, [streams[0]]);
        await consumer.NextReadingAsync();
        await gateway.DisposeAsync();
        await consumer.NextStateAsync(UpstreamState.Stale);

        // Something accepts the reconnect attempt and then never answers it, as a frozen or half-stopped gateway does.
        using var silent = new TcpListener(IPAddress.Loopback, port);
        silent.Start();
        using var held = await silent.AcceptSocketAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(40), Ct);
        silent.Stop();

        var restarted = DateTimeOffset.UtcNow;
        using var again = await StartGatewayAsync("history.db", port);
        await Poll.UntilAsync(async () => await UpstreamAsync(http) == UpstreamState.Live, "live status");
        await consumer.NextStateAsync(UpstreamState.Live);
        await Poll.UntilAsync(async () => (await consumer.NextReadingAsync()).ReceivedTime > restarted, "readings after restart");
    }

    [Fact]
    public async Task A_replaced_gateway_history_is_shown_as_incomplete_coverage()
    {
        var gateway = await StartGatewayAsync("history.db");
        var port = gateway.BaseAddress.Port;
        await using var bff = await StartBffAsync(gateway.BaseAddress);
        using var http = Http(bff);
        await Poll.UntilAsync(async () => await RecordCountAsync(http) > 0, "records");

        await gateway.DisposeAsync();
        using var replaced = await StartGatewayAsync("replaced.db", port);

        await Poll.UntilAsync(
            async () => (await GetAsync<CollectionDto[]>(http, "api/collection"))[0].Coverage == CollectionCoverage.Incomplete,
            "incomplete coverage");
        var collection = (await GetAsync<CollectionDto[]>(http, "api/collection"))[0];
        Assert.Contains(collection.Gaps, gap => gap.Reason == HistoryErrors.ForeignCheckpoint);
        await Poll.UntilAsync(async () => await RecordCountAsync(http) > collection.RecordCount, "collection from the new baseline");
    }

    [Fact]
    public async Task A_downstream_trace_reaches_the_gateway_and_logs_carry_no_payload()
    {
        using var gateway = await StartGatewayAsync("history.db");
        await using var bff = await StartBffAsync(gateway.BaseAddress);
        using var http = Http(bff);
        var streams = await NumericStreamsAsync(http);
        await using var consumer = await Consumer.ConnectAsync(http, [.. streams]);
        var values = new HashSet<string>(StringComparer.Ordinal);
        await Poll.UntilAsync(
            async () =>
            {
                var raw = (await consumer.NextReadingAsync()).Value!.Value.GetRawText();
                // Long decimals only: short numbers occur in logs for unrelated reasons.
                if (raw.Length >= 5 && raw.Contains('.', StringComparison.Ordinal))
                {
                    values.Add(raw);
                }

                return values.Count >= 3;
            },
            "distinctive values");
        observations.CurrentQueryTraceParents.Clear();

        const string Trace = "4bf92f3577b34da6a3ce929d0e0e4736";
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/gateways/primary/current?stream={streams[0].Stream}");
        request.Headers.Add("traceparent", $"00-{Trace}-00f067aa0ba902b7-01");
        using var response = await http.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEmpty((await response.Content.ReadFromJsonAsync<ReadingsDto>(Json, Ct))!.Readings);
        Assert.Contains(observations.CurrentQueryTraceParents, parent => parent.Contains(Trace, StringComparison.Ordinal));
        Assert.NotEmpty(logs.Messages);
        Assert.DoesNotContain(logs.Messages, message => values.Any(value => Carries(message, value)));
    }

    [Theory]
    [InlineData("""{"x":2.812,"y":1}""", "2.812", true)]
    [InlineData("value=2.812", "2.812", true)]
    [InlineData("Latest value 2.812.", "2.812", true)]
    [InlineData("readings [-12.019]", "-12.019", true)]
    [InlineData("12.8123ms, then the reading 2.812", "2.812", true)]
    [InlineData("Request finished - 200 - 12.8123ms", "2.812", false)]
    [InlineData("Received response headers after 2.8127ms - 200", "2.812", false)]
    [InlineData("Received response headers after 42.812ms - 200", "2.812", false)]
    [InlineData("10:15:12.812 heartbeat", "2.812", false)]
    public void A_logged_payload_value_is_told_apart_from_digits_inside_another_number(string message, string value, bool carried) =>
        Assert.Equal(carried, Carries(message, value));

    /// <summary>
    /// Whether <paramref name="message"/> holds <paramref name="value"/> as a number of its own. Trace logs are full of
    /// request durations and timestamps, whose digits can contain a short decimal by chance.
    /// </summary>
    private static bool Carries(string message, string value) =>
        Regex.IsMatch(message, $@"(?<!\d){Regex.Escape(value)}(?!\d|ms\b)", RegexOptions.CultureInvariant);

    [Fact]
    public async Task An_unreachable_gateway_does_not_block_start_up_and_bad_requests_are_refused()
    {
        await using var bff = await StartBffAsync(new Uri("http://127.0.0.1:1/"));
        using var http = Http(bff);

        Assert.Equal(UpstreamState.Disconnected, await UpstreamAsync(http));
        Assert.Empty(await GetAsync<ReadingDto[]>(http, "api/records?gateway=primary"));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(new Uri("api/gateways/other/streams", UriKind.Relative), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(new Uri("api/gateways/primary/live?stream=nonsense", UriKind.Relative), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync(new Uri("api/gateways/primary/streams", UriKind.Relative), Ct)).StatusCode);
    }

    [Fact]
    public void Ambiguous_gateway_configuration_is_rejected() =>
        Assert.Throws<InvalidOperationException>(() => BffHost.Build(
        [
            "--Bff:Gateways:0:Name=a", "--Bff:Gateways:0:BaseAddress=http://127.0.0.1:5080/",
            "--Bff:Gateways:1:Name=b", "--Bff:Gateways:1:BaseAddress=http://127.0.0.1:5080",
        ]));

    private Task<TestGateway> StartGatewayAsync(string history, int port = 0) =>
        TestGateway.StartAsync(Path.Combine(directory, history), observations, port);

    private async Task<WebApplication> StartBffAsync(Uri gateway, params string[] settings)
    {
        var app = BffHost.Build(
            [
                "--urls=http://127.0.0.1:0",
                "--environment=Production",
                $"--contentRoot={directory}",
                "--Bff:Gateways:0:Name=primary",
                $"--Bff:Gateways:0:BaseAddress={gateway}",
                "--Bff:DatabasePath=bff.db",
                "--Bff:CollectIntervalMs=100",
                "--Bff:RetryDelayMs=100",
                .. settings,
            ],
            builder =>
            {
                builder.Logging.ClearProviders();
                builder.Logging.AddProvider(logs);
                builder.Logging.SetMinimumLevel(LogLevel.Trace);
            });
        await app.StartAsync(Ct);
        if (gateway.Port != 1)
        {
            var link = app.Services.GetRequiredService<GatewayLink>();
            await Poll.UntilAsync(() => link.IsConnected, "the BFF to connect");
        }

        return app;
    }

    // No propagation of its own: the hosted gateway's instrumentation is process-wide and would replace a test's traceparent.
    private static HttpClient Http(WebApplication bff) =>
        new(new SocketsHttpHandler { ActivityHeadersPropagator = null }) { BaseAddress = new Uri(bff.Urls.First() + "/") };

    private static async Task<T> GetAsync<T>(HttpClient http, string path) => (await http.GetFromJsonAsync<T>(path, Json, Ct))!;

    private static async Task<StreamDto[]> NumericStreamsAsync(HttpClient http)
    {
        var streams = (await GetAsync<StreamDto[]>(http, "api/gateways/primary/streams"))
            .Where(stream => stream.Kind is "int32" or "float64").ToArray();
        Assert.True(streams.Length >= 2);
        return streams;
    }

    private static async Task<long> RecordCountAsync(HttpClient http) => (await GetAsync<CollectionDto[]>(http, "api/collection"))[0].RecordCount;

    private static async Task<UpstreamState> UpstreamAsync(HttpClient http) => (await GetAsync<GatewayStatusDto[]>(http, "api/status"))[0].State;

    /// <summary>One downstream consumer of the server-sent events.</summary>
    private sealed class Consumer(HttpResponseMessage response, IAsyncEnumerator<SseItem<string>> events) : IAsyncDisposable
    {
        private readonly Queue<ReadingDto> readings = new();

        public static async Task<Consumer> ConnectAsync(HttpClient http, IReadOnlyList<StreamDto> streams)
        {
            var query = string.Join('&', streams.Select(stream => "stream=" + stream.Stream));
            var response = await http.GetAsync(new Uri("api/gateways/primary/live?" + query, UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var stream = await response.Content.ReadAsStreamAsync(Ct);
            return new(response, SseParser.Create(stream).EnumerateAsync(Ct).GetAsyncEnumerator(Ct));
        }

        public async Task<ReadingDto> NextReadingAsync()
        {
            while (readings.Count == 0)
            {
                Collect(await NextAsync());
            }

            return readings.Dequeue();
        }

        public async Task NextStateAsync(UpstreamState expected)
        {
            while (true)
            {
                var item = await NextAsync();
                if (item.EventType == "upstream" && JsonSerializer.Deserialize<UpstreamDto>(item.Data, Json)!.State == expected)
                {
                    return;
                }

                Collect(item);
            }
        }

        public async ValueTask DisposeAsync()
        {
            response.Dispose();
            try
            {
                await events.DisposeAsync();
            }
            catch (NotSupportedException)
            {
                // A read was abandoned by a timed-out wait.
            }
        }

        private void Collect(SseItem<string> item)
        {
            if (item.EventType == "readings")
            {
                foreach (var reading in JsonSerializer.Deserialize<ReadingsDto>(item.Data, Json)!.Readings)
                {
                    readings.Enqueue(reading);
                }
            }
        }

        private async Task<SseItem<string>> NextAsync()
        {
            Assert.True(await events.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60), Ct), "The event stream ended.");
            return events.Current;
        }
    }

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}
