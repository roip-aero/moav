using Moav.Contracts.Serialization;

namespace Moav.Contracts.System;

/// <summary>
/// Response of <c>GET /api/v1/system/capabilities</c>: what this deployment supports and the ceilings it enforces.
/// </summary>
/// <param name="ApiVersion">API major.minor.</param>
/// <param name="Features">
/// Supported features. History features are listed only when history is enabled, operation and request features only when
/// the provider executes operations.
/// </param>
/// <param name="Limits">Effective resource ceilings.</param>
public sealed record SystemCapabilities(string ApiVersion, IReadOnlyList<string> Features, CapabilityLimits Limits)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string> Features { get; init => field = Snapshot.List(value); } = Snapshot.List(Features);
}

/// <summary>Effective ceilings (operations.md "Resource ceilings").</summary>
/// <param name="MaxConnections">Hub connections served by the gateway.</param>
/// <param name="MaxEntities">Catalog entities.</param>
/// <param name="MaxStreamIdentities">Active stream identities.</param>
/// <param name="MaxSignalStreamsPerConnection">Signal streams one connection may select.</param>
/// <param name="MaxReportStreamsPerConnection">Report streams one connection may select.</param>
/// <param name="MaxBatchItems">Observations in one live batch.</param>
/// <param name="MaxBatchDelayMs">Longest batching delay of an eligible observation.</param>
/// <param name="MaxIncomingReportBytes">Size of one incoming report.</param>
/// <param name="MaxJsonDepth">Nesting depth of one incoming report.</param>
/// <param name="MaxIdentifierLength">Characters in an identifier.</param>
/// <param name="History">History ceilings, absent when history is disabled.</param>
/// <param name="Operations">Operation and request ceilings, absent for a read-only provider.</param>
public sealed record CapabilityLimits(
    int MaxConnections,
    int MaxEntities,
    int MaxStreamIdentities,
    int MaxSignalStreamsPerConnection,
    int MaxReportStreamsPerConnection,
    int MaxBatchItems,
    int MaxBatchDelayMs,
    int MaxIncomingReportBytes,
    int MaxJsonDepth,
    int MaxIdentifierLength,
    HistoryCapabilityLimits? History,
    OperationCapabilityLimits? Operations);

/// <summary>History ceilings.</summary>
/// <param name="RetentionMinutes">Configured retention by receipt time.</param>
/// <param name="MaxConcurrentQueries">Historical queries served at once.</param>
/// <param name="MaxConcurrentExports">Exports streamed at once.</param>
public sealed record HistoryCapabilityLimits(int RetentionMinutes, int MaxConcurrentQueries, int MaxConcurrentExports);

/// <summary>Operation and request ceilings.</summary>
/// <param name="MaxInputBytes">Size of one operation input.</param>
/// <param name="MaxOutputBytes">Size of one operation output.</param>
/// <param name="MaxPendingRequests">Accepted requests not yet finished.</param>
/// <param name="MaxSubscriptionsPerConnection">Request subscriptions of one connection.</param>
/// <param name="MaxFilterIdsPerConnection">Identifiers one connection may filter on.</param>
public sealed record OperationCapabilityLimits(
    int MaxInputBytes,
    int MaxOutputBytes,
    int MaxPendingRequests,
    int MaxSubscriptionsPerConnection,
    int MaxFilterIdsPerConnection);
