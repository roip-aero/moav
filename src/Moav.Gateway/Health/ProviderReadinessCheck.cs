using Microsoft.Extensions.Diagnostics.HealthChecks;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Health;

/// <summary>
/// Readiness of the configured provider: healthy only once the catalog validated and the provider started. Startup progress,
/// an invalid catalog, background failures and shutdown all report unhealthy with a short reason.
/// </summary>
internal sealed class ProviderReadinessCheck(GatewayRuntime runtime) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var (status, detail) = runtime.Status;
        return Task.FromResult(status == RuntimeStatus.Ready
            ? HealthCheckResult.Healthy(detail)
            : HealthCheckResult.Unhealthy(detail));
    }
}
