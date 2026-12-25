using System.Reflection;
using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Application.Requests.Admission;
using Moav.Contracts.Identity;
using Moav.Contracts.System;
using Moav.Gateway.Composition;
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
        api.MapGet("/system/capabilities", GetCapabilities);
        api.MapGet("/system/health", (OperationalHealth health) => health.Current());
        api.MapGet("/system/provider", (OperationalHealth health) => health.Provider());
        api.MapGet("/system/diagnostics", (OperationalHealth health) => health.Diagnostics());
    }

    // Features are advertised only once a catalog is loaded, and only for what this deployment can actually do.
    private static SystemCapabilities GetCapabilities(GatewayRuntime runtime, IOptions<IngestionOptions> ingestionOptions,
        IOptions<DeliveryOptions> delivery, IOptions<GatewayOptions> gateway, IOptions<HistoryOptions> historyOptions,
        IOptions<RequestOptions> requestOptions)
    {
        var ingestion = ingestionOptions.Value;
        var data = runtime.Data;
        var history = historyOptions.Value;
        var requests = requestOptions.Value;
        var operations = data is not null && runtime.Provider?.Operations is not null &&
            data.Catalog.Manifest.Operations is { Count: > 0 };

        List<string> features = [];
        if (data is not null)
        {
            features.AddRange(DataFeatures);
            features.AddRange(["reports.current", "reports.live", "health.live"]);
            if (history.Enabled)
            {
                features.AddRange(["history.query", "history.export", "history.recovery"]);
            }

            if (operations)
            {
                features.AddRange(["operations.execute", "requests.live"]);
            }
        }

        return new SystemCapabilities(ApiVersions.Current, features, new CapabilityLimits(
            delivery.Value.MaxConnections,
            gateway.Value.MaxEntities,
            gateway.Value.MaxStreamIdentities,
            ingestion.MaxSignalStreamsPerSubscription,
            ingestion.MaxReportStreamsPerSubscription,
            SubscriptionDispatcher.MaxBatchItems,
            SubscriptionDispatcher.MaxBatchDelayMs,
            ingestion.MaxReportBytes,
            ingestion.MaxDepth,
            ResourceId.MaxLength,
            history.Enabled
                ? new HistoryCapabilityLimits(history.RetentionMinutes, HistoryEndpoints.MaximumQueries, HistoryEndpoints.MaximumExports)
                : null,
            operations
                ? new OperationCapabilityLimits(SubmissionEnvelope.MaximumInputBytes, requests.MaximumOutputBytes, requests.MaximumPending,
                    requests.MaxSubscriptionsPerConnection, requests.MaxFilterIdsPerConnection)
                : null));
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
