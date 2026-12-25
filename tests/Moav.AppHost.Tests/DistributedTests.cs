using System.Net;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Moav.AppHost.Tests;

/// <summary>The AppHost's gateway and BFF as separate processes, with the demo off so that npm ci is not needed.</summary>
public sealed class DistributedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_bff_finds_the_gateway_and_recovers_from_its_restart()
    {
        await using var system = await SystemUnderTest.StartAsync();
        using var gateway = Http.For(system.App, "gateway");
        using var bff = Http.For(system.App, "bff");

        // Readiness and health. The AppHost's own probes made both resources healthy.
        Assert.NotNull(await Http.TryGetAsync(gateway, "health/ready", Ct));
        Assert.Equal(HttpStatusCode.OK, (await bff.GetAsync(new Uri("health/live", UriKind.Relative), Ct)).StatusCode);
        await Poll.UntilAsync(async token => await UpstreamAsync(bff, token) == "connected", "a connected upstream");

        // Discovery: the test ports are random, so only the injected endpoint leads to this gateway.
        Assert.NotEqual(5080, gateway.BaseAddress!.Port);
        var stream = await NumericStreamAsync(bff);
        using var response = await bff.GetAsync(
            new Uri($"api/gateways/primary/live?stream={stream}", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var body = await response.Content.ReadAsStreamAsync(Ct);
        await using var events = SseParser.Create(body).EnumerateAsync(Ct).GetAsyncEnumerator(Ct);
        await ReadingAfterAsync(events, DateTimeOffset.MinValue);
        await Poll.UntilAsync(async token => await RecordCountAsync(bff, token) > 0, "local records");
        var started = await StartTimeAsync(system.App, "bff");

        await CommandAsync(system.App, "gateway", KnownResourceCommands.StopCommand);
        await Poll.UntilAsync(async token => await UpstreamAsync(bff, token) is "reconnecting" or "unavailable", "the upstream to be lost");
        Assert.Equal(HttpStatusCode.OK, (await bff.GetAsync(new Uri("health/live", UriKind.Relative), Ct)).StatusCode);
        var stored = await RecordCountAsync(bff, Ct);
        Assert.True(stored > 0);
        var records = await Http.TryGetAsync(bff, "api/records?gateway=primary", Ct);
        Assert.NotEqual(0, records!.Value.GetArrayLength());

        var restarted = DateTimeOffset.UtcNow;
        await CommandAsync(system.App, "gateway", KnownResourceCommands.StartCommand);

        // The same downstream response and the same BFF process receive values from the new gateway.
        await ReadingAfterAsync(events, restarted);
        await Poll.UntilAsync(async token => await UpstreamAsync(bff, token) == "connected", "the upstream to return");
        await Poll.UntilAsync(async token => await RecordCountAsync(bff, token) > stored, "collection to resume");
        Assert.Equal(started, await StartTimeAsync(system.App, "bff"));
    }

    [Fact]
    public async Task One_trace_spans_the_bff_and_the_gateway_and_bff_logs_carry_no_payload()
    {
        await using var system = await SystemUnderTest.StartAsync();
        using var bff = Http.For(system.App, "bff");
        await Poll.UntilAsync(async token => await UpstreamAsync(bff, token) == "connected", "a connected upstream");
        var stream = await NumericStreamAsync(bff);
        await Poll.UntilAsync(async token => await RecordCountAsync(bff, token) > 0, "local records");

        // Read values through the BFF's live and query paths, to look for them in its logs afterwards.
        var values = new HashSet<string>(StringComparer.Ordinal);
        await Poll.UntilAsync(
            async token =>
            {
                var current = await Http.TryGetAsync(bff, $"api/gateways/primary/current?stream={stream}", token);
                foreach (var reading in current?.GetProperty("readings").EnumerateArray() ?? default)
                {
                    var raw = reading.GetProperty("value").GetRawText();
                    // Long decimals only: short numbers occur in logs for unrelated reasons.
                    if (raw.Length >= 5 && raw.Contains('.', StringComparison.Ordinal))
                    {
                        values.Add(raw);
                    }
                }

                return values.Count >= 3;
            },
            "distinctive values");

        const string Trace = "4bf92f3577b34da6a3ce929d0e0e4736";
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/gateways/primary/current?stream={stream}");
        request.Headers.Add("traceparent", $"00-{Trace}-00f067aa0ba902b7-01");
        using var response = await bff.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The gateway's own record of the request it received, with the scope its server activity opened.
        await Poll.UntilAsync(
            _ => Task.FromResult(system.GatewayLogs.Lines.Any(line =>
                line.Contains(Trace, StringComparison.Ordinal) && line.Contains("/current/signals/query", StringComparison.Ordinal))),
            "the gateway to log the request under the downstream trace");

        // The BFF's record of the downstream request carries the same trace, which also shows the capture works.
        await Poll.UntilAsync(
            _ => Task.FromResult(system.BffLogs.Lines.Any(line => line.Contains(Trace, StringComparison.Ordinal))),
            "the BFF to log under the downstream trace");
        Assert.DoesNotContain(system.BffLogs.Lines, line => values.Any(value => line.Contains(value, StringComparison.Ordinal)));
        string[] payloadFields = ["\"value\"", "\"observationRef\"", "\"sourceTimestamp\"", "\"observations\""];
        Assert.DoesNotContain(system.BffLogs.Lines, line => payloadFields.Any(field => line.Contains(field, StringComparison.OrdinalIgnoreCase)));
    }

    private static async Task<string?> UpstreamAsync(HttpClient bff, CancellationToken cancellationToken) =>
        (await Http.TryGetAsync(bff, "health/ready", cancellationToken))?.GetProperty("upstream")[0].GetProperty("state").GetString();

    private static async Task<long> RecordCountAsync(HttpClient bff, CancellationToken cancellationToken) =>
        (await Http.TryGetAsync(bff, "api/collection", cancellationToken))?[0].GetProperty("recordCount").GetInt64() ?? 0;

    private static async Task<string> NumericStreamAsync(HttpClient bff)
    {
        var streams = await Http.TryGetAsync(bff, "api/gateways/primary/streams", Ct);
        return streams!.Value.EnumerateArray()
            .First(stream => stream.GetProperty("kind").GetString() == "float64")
            .GetProperty("stream").GetString()!;
    }

    private static async Task ReadingAfterAsync(IAsyncEnumerator<SseItem<string>> events, DateTimeOffset after)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(Poll.Limit);
        while (true)
        {
            Assert.True(await events.MoveNextAsync().AsTask().WaitAsync(deadline.Token), "The event stream ended.");
            if (events.Current.EventType == "readings"
                && JsonElement.Parse(events.Current.Data).GetProperty("readings").EnumerateArray()
                    .Any(reading => reading.GetProperty("receivedTime").GetDateTimeOffset() > after))
            {
                return;
            }
        }
    }

    private static async Task CommandAsync(DistributedApplication app, string resource, string command)
    {
        var result = await app.Services.GetRequiredService<ResourceCommandService>()
            .ExecuteCommandAsync(resource, command, Ct)
            .WaitAsync(Poll.Limit, Ct);
        Assert.True(result.Success, $"{command} of {resource} failed.");
    }

    private static async Task<DateTime?> StartTimeAsync(DistributedApplication app, string resource)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(Poll.Limit);
        var state = await app.ResourceNotifications.WaitForResourceAsync(
            resource, current => current.Snapshot.StartTimeStamp is not null, deadline.Token);
        return state.Snapshot.StartTimeStamp;
    }

    /// <summary>One started AppHost with its own temporary databases and both processes' console output.</summary>
    private sealed class SystemUnderTest(DistributedApplication app, string directory) : IAsyncDisposable
    {
        public DistributedApplication App => app;

        public ResourceLogs GatewayLogs { get; private set; } = null!;

        public ResourceLogs BffLogs { get; private set; } = null!;

        public static async Task<SystemUnderTest> StartAsync()
        {
            var directory = Directory.CreateTempSubdirectory("moav-apphost-").FullName;
            var builder = await DistributedApplicationTestingBuilder
                .CreateAsync<Projects.Moav_AppHost>(["--Bff:Enabled=true", "--Demo:Enabled=false"], Ct);

            Configure(builder, "gateway", new()
            {
                ["History__Path"] = Path.Combine(directory, "history.db"),
                ["Requests__Path"] = Path.Combine(directory, "requests.db"),
                // One console line per request, with the trace ID of the request's scope.
                ["Logging__LogLevel__Microsoft.AspNetCore.Hosting.Diagnostics"] = "Information",
                ["Logging__Console__FormatterName"] = "json",
                ["Logging__Console__FormatterOptions__IncludeScopes"] = "true",
            });
            Configure(builder, "bff", new()
            {
                ["Bff__DatabasePath"] = Path.Combine(directory, "bff.db"),
                ["Bff__CollectIntervalMs"] = "200",
                // Export is wired, to a collector that is not there: that must disturb nothing.
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:1",
                // The most talkative setting an operator is likely to use must not reveal payloads either.
                ["Logging__LogLevel__Default"] = "Debug",
                ["Logging__Console__FormatterName"] = "json",
                ["Logging__Console__FormatterOptions__IncludeScopes"] = "true",
            });

            var app = await builder.BuildAsync(Ct);
            var system = new SystemUnderTest(app, directory);
            try
            {
                await app.StartAsync(Ct).WaitAsync(Poll.Limit, Ct);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                deadline.CancelAfter(Poll.Limit);
                await app.ResourceNotifications.WaitForResourceHealthyAsync("gateway", deadline.Token);
                await app.ResourceNotifications.WaitForResourceHealthyAsync("bff", deadline.Token);
                // Only a started resource has the instance its console is filed under; earlier lines are replayed.
                system.GatewayLogs = new(app, "gateway");
                system.BffLogs = new(app, "bff");
                return system;
            }
            catch
            {
                await system.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            // Null when start-up failed.
            foreach (var logs in new[] { GatewayLogs, BffLogs }.OfType<ResourceLogs>())
            {
                await logs.DisposeAsync();
            }

            await app.DisposeAsync();
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A stopped process can hold a file a moment longer; a leftover temporary directory fails no test.
            }
        }

        private static void Configure(IDistributedApplicationTestingBuilder builder, string name, Dictionary<string, string> environment)
        {
            var resource = builder.CreateResourceBuilder((ProjectResource)builder.Resources.Single(r => r.Name == name));
            foreach (var (key, value) in environment)
            {
                resource.WithEnvironment(key, value);
            }
        }
    }
}
