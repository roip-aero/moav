using System.Net.Http.Json;
using Moav.Contracts.Serialization;
using Moav.Contracts.System;

namespace Moav.Gateway.Tests.Telemetry;

/// <summary><c>GET /api/v1/system/capabilities</c> advertises only what the deployment can do.</summary>
public sealed class CapabilitiesTests
{
    [Fact]
    public async Task An_operating_provider_with_history_advertises_both_with_their_limits()
    {
        var capabilities = await GetAsync(new()
        {
            ["Provider:CatalogPath"] = Path.Combine(AppContext.BaseDirectory, "fixtures", "requests", "operations-catalog.json"),
            ["History:Enabled"] = "true",
            ["History:RetentionMinutes"] = "90",
            ["Gateway:MaxEntities"] = "40",
            ["Gateway:MaxStreamIdentities"] = "5000",
            ["Ingestion:MaxConnections"] = "7",
            ["Requests:MaximumPending"] = "12",
        });

        Assert.Equal(ApiVersions.Current, capabilities.ApiVersion);
        Assert.Equal(
            ["signals.current", "signals.live", "reports.current", "reports.live", "health.live",
                "history.query", "history.export", "history.recovery", "operations.execute", "requests.live"],
            capabilities.Features);
        var limits = capabilities.Limits;
        Assert.Equal((7, 40, 5000), (limits.MaxConnections, limits.MaxEntities, limits.MaxStreamIdentities));
        Assert.Equal((500, 50), (limits.MaxBatchItems, limits.MaxBatchDelayMs));
        Assert.Equal((256 * 1024, 32, 256), (limits.MaxIncomingReportBytes, limits.MaxJsonDepth, limits.MaxIdentifierLength));
        Assert.Equal(new HistoryCapabilityLimits(90, 16, 2), limits.History);
        Assert.Equal(12, limits.Operations!.MaxPendingRequests);
        Assert.Equal((256 * 1024, 1024 * 1024), (limits.Operations.MaxInputBytes, limits.Operations.MaxOutputBytes));
    }

    [Fact]
    public async Task A_read_only_provider_without_history_advertises_neither()
    {
        var capabilities = await GetAsync(new() { ["Provider:Type"] = "Benchmark", ["History:Enabled"] = "false" });

        Assert.Contains("signals.live", capabilities.Features);
        Assert.DoesNotContain(capabilities.Features, f => f.StartsWith("operations", StringComparison.Ordinal)
            || f.StartsWith("requests", StringComparison.Ordinal) || f.StartsWith("history", StringComparison.Ordinal));
        Assert.Null(capabilities.Limits.Operations);
        Assert.Null(capabilities.Limits.History);
    }

    private static async Task<SystemCapabilities> GetAsync(Dictionary<string, string?> settings)
    {
        await using var host = new TelemetryHost(settings);
        await host.WaitUntilReadyAsync();
        using var client = host.CreateClient();
        return (await client.GetFromJsonAsync<SystemCapabilities>(
            new Uri("/api/v1/system/capabilities", UriKind.Relative), MoavJson.Options, TestContext.Current.CancellationToken))!;
    }
}
