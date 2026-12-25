using System.Reflection;
using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Contracts.System;
using Moav.Gateway.Health;
using Moav.Gateway.Hubs;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Api;

/// <summary><c>GET /system/info</c>: versions, session, adapter, sources, catalog revision, features and limits.</summary>
internal static class SystemEndpoints
{
    /// <summary>Optional features served once a catalog is available.</summary>
    public static readonly IReadOnlyList<string> DataFeatures = ["signals.current", "signals.live"];

    private static readonly string GatewayVersion =
        typeof(SystemEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(SystemEndpoints).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/system/info", GetInfo);
        api.MapGet("/system/health", (OperationalHealth health) => health.Current());
        api.MapGet("/system/provider", (OperationalHealth health) => health.Provider());
        api.MapGet("/system/diagnostics", (OperationalHealth health) => health.Diagnostics());
    }

    private static SystemInfo GetInfo(GatewayRuntime runtime, IOptions<IngestionOptions> ingestionOptions)
    {
        var ingestion = ingestionOptions.Value;
        var data = runtime.Data;
        return new SystemInfo(
            GatewayVersion,
            ApiVersions.Current,
            runtime.GatewaySessionId,
            runtime.AdapterInstanceId,
            data is null ? [] : [.. data.Catalog.Manifest.Sources.Select(source => source.ProviderId)],
            data?.Catalog.Revision,
            data is null ? [] : DataFeatures,
            new GatewayLimits(
                ingestion.MaxSignalStreamsPerSubscription,
                SubscriptionDispatcher.MaxBatchItems,
                SubscriptionDispatcher.MaxBatchDelayMs,
                ingestion.MaxReportBytes));
    }
}
