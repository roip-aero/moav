using Microsoft.Extensions.Diagnostics.HealthChecks;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Health;

/// <summary>
/// Readiness of the configured provider: healthy only once the catalog validated and the provider started. Startup progress,
/// an invalid catalog, background failures and shutdown all report unhealthy with a short reason.
/// </summary>
internal sealed class ProviderReadinessCheck(GatewayRuntime runtime, HistoryRuntime history, GatewayLedger ledger) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var (status, detail) = runtime.Status;
        if (status == RuntimeStatus.Ready && history.Degraded)
        {
            return Task.FromResult(HealthCheckResult.Degraded("Live ready, history degraded"));
        }
        if (status == RuntimeStatus.Ready && !ledger.Available)
        {
            return Task.FromResult(HealthCheckResult.Degraded("Live ready, requests unavailable"));
        }
        return Task.FromResult(status == RuntimeStatus.Ready
            ? HealthCheckResult.Healthy(detail)
            : HealthCheckResult.Unhealthy(detail));
    }
}
