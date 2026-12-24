using Microsoft.Extensions.Diagnostics.HealthChecks;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Health;

/// <summary>
/// Readiness of the configured provider: healthy only once the catalog validated and the provider started. Startup progress,
/// an invalid catalog, background failures and shutdown all report unhealthy with a short reason.
/// </summary>
internal sealed class ProviderReadinessCheck(GatewayRuntime runtime, HistoryRuntime history, RequestRuntime requests, GatewayLedger ledger) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var (status, detail) = runtime.Status;
        if (status != RuntimeStatus.Ready)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy(detail));
        }

        // Optional stores can fail independently, including during the same startup.
        List<string> reasons = [];
        if (!history.Initialized)
        {
            reasons.Add("History degraded: initialization failed");
        }
        else if (history.Degraded)
        {
            reasons.Add("History degraded: recording loss, uncertainty or maintenance failure");
        }

        if (!requests.Initialized)
        {
            reasons.Add("Request ledger degraded: initialization pending, retrying");
        }
        else if (!ledger.Available)
        {
            reasons.Add("Request ledger degraded: last operation failed");
        }

        return Task.FromResult(reasons.Count == 0
            ? HealthCheckResult.Healthy(detail)
            : HealthCheckResult.Degraded(string.Join(". ", reasons)));
    }
}
