using System.Text.Json;
using Moav.Contracts.System;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Health;

internal sealed class OperationalHealth(GatewayRuntime runtime, HistoryRuntime history, RequestRuntime requests, GatewayLedger ledger)
{
    public ProviderStatus Provider()
    {
        var sources = runtime.Provider?.Health?.Current.Sources ?? [];
        return new(runtime.AdapterInstanceId, [.. sources.Select(s => new OriginHealth(s.ProviderId,
            JsonNamingPolicy.CamelCase.ConvertName(s.Connectivity.ToString()),
            JsonNamingPolicy.CamelCase.ConvertName(s.Activity.ToString()), s.ReasonCode, s.ChangedAt))]);
    }

    public SystemHealth Current()
    {
        var sources = Provider().Sources;
        var ready = runtime.Status.Status == RuntimeStatus.Ready;
        var provider = !ready ? "unhealthy" : sources.Any(s => s.Connectivity != "connected" ||
            s.Activity is "silent" or "degraded" or "unavailable") ? "degraded" : "healthy";
        var components = new ComponentHealth(provider,
            history.Initialized && !history.Degraded ? "healthy" : "degraded",
            requests.Initialized && ledger.Available ? "healthy" : "degraded");
        var aggregate = provider == "healthy" && (components.History == "degraded" || components.Requests == "degraded")
            ? "degraded" : provider;
        return new(aggregate, components, sources);
    }

    public SystemDiagnostics Diagnostics()
    {
        var c = runtime.Data?.Processor.Counters;
        var counts = runtime.Provider?.Diagnostics?.GetCounts() ?? [];
        return new(new(c?.Accepted ?? 0, c?.Rejected ?? 0, c?.Duplicates ?? 0, c?.IdentityConflicts ?? 0,
            c?.OutOfOrder ?? 0, c?.DuplicateWindowEvictions ?? 0), [.. counts.Select(s =>
                new OriginCounters(s.ProviderId, s.Attempted, s.Suppressed, s.Emitted, s.Duplicate, s.Delayed, s.Malformed))]);
    }
}
