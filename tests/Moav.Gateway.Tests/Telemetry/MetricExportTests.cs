using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace Moav.Gateway.Tests.Telemetry;

[Collection<IsolatedTelemetry>]
public sealed class MetricExportTests
{
    [Fact]
    public async Task Every_gateway_meter_is_registered_for_export()
    {
        using var exporter = new InMemoryMetrics();
        await using var host = new TelemetryHost
        {
            Services_ = services => services.ConfigureOpenTelemetryMeterProvider(
                (_, metrics) => metrics.AddReader(new BaseExportingMetricReader(exporter))),
        };
        await host.WaitUntilReadyAsync();
        using var client = host.CreateClient();
        using (var rejected = await client.PostAsync(new Uri("/api/v1/requests", UriKind.Relative),
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken))
        {
            Assert.False(rejected.IsSuccessStatusCode);
        }

        var provider = host.Services.GetRequiredService<MeterProvider>();
        string[] expected = ["Moav.Ingestion", "Moav.Gateway", "Moav.Gateway.Requests"];
        await Eventually.TrueAsync(() =>
        {
            provider.ForceFlush();
            return expected.All(exporter.Measured.ContainsKey);
        }, "a measurement from each meter");
    }

    /// <summary>Keeps the names of the meters that exported at least one metric point.</summary>
    private sealed class InMemoryMetrics : BaseExporter<Metric>
    {
        public ConcurrentDictionary<string, bool> Measured { get; } = new(StringComparer.Ordinal);

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                foreach (var _ in metric.GetMetricPoints())
                {
                    Measured[metric.MeterName] = true;
                    break;
                }
            }

            return ExportResult.Success;
        }
    }
}
