using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Moav.ServiceDefaults;

namespace Moav.Gateway.Tests.Telemetry;

/// <summary>Telemetry failure cannot stop the gateway (operations.md "Evidence and degradation").</summary>
[Collection<IsolatedTelemetry>]
public sealed class TelemetryOutageTests
{
    [Fact]
    public async Task An_unreachable_collector_does_not_affect_readiness_ingestion_queries_or_shutdown()
    {
        var token = TestContext.Current.CancellationToken;
        using var exporterEvents = new ExporterErrors();
        var host = new TelemetryHost(new() { ["History:Enabled"] = "true" });
        await using (host)
        {
            host.HostSettings[ServiceDefaultsExtensions.OtlpEndpointKey] = $"http://127.0.0.1:{ClosedPort()}";
            host.HostSettings["OTEL_BSP_SCHEDULE_DELAY"] = "100";
            host.HostSettings["OTEL_BLRP_SCHEDULE_DELAY"] = "100";
            host.HostSettings["OTEL_METRIC_EXPORT_INTERVAL"] = "100";

            await host.WaitUntilReadyAsync();
            using var client = host.CreateClient();
            await Eventually.TrueAsync(() => host.Runtime.Data!.Processor.Counters.Accepted > 0, "ingestion");
            using var response = await client.PostAsJsonAsync(new Uri("/api/v1/current/signals/query", UriKind.Relative),
                new { streams = new[] { new { providerId = "demo.uav-a", entityId = "unit-a", signalId = "a.level" } } }, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = (await response.Content.ReadFromJsonAsync<JsonObject>(token))!;
            Assert.Contains("\"value\"", body.ToJsonString(), StringComparison.Ordinal);

            // The exporter really is configured and failing.
            await Eventually.TrueAsync(() => exporterEvents.Failed, "a failed export", ProviderGatewayFactory.StartupGuard);

            var shutdown = Stopwatch.StartNew();
            await host.DisposeAsync();
            Assert.True(shutdown.Elapsed < ServiceDefaultsExtensions.DefaultShutdownTimeout, $"Shutdown took {shutdown.Elapsed}.");
        }
    }

    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class ExporterErrors : EventListener
    {
        private volatile bool failed;

        public bool Failed => failed;

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "OpenTelemetry-Exporter-OpenTelemetryProtocol")
            {
                EnableEvents(eventSource, EventLevel.Warning);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData) => failed = true;
    }
}
