using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Moav.Gateway.Health;

/// <summary>
/// Readiness check used while no provider is composed. Reports <see cref="HealthStatus.Unhealthy"/>
/// because no data service (catalog, current values, live delivery) can be served without a provider.
/// </summary>
internal sealed class NoProviderHealthCheck : IHealthCheck
{
    public const string Name = "provider";

    public const string Description = "no provider configured";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(HealthCheckResult.Unhealthy(Description));
}
