using Moav.Contracts.Serialization;

namespace Moav.Contracts.System;

/// <summary>Response of <c>GET /api/v1/system/info</c>.</summary>
/// <param name="GatewayVersion">Gateway build version.</param>
/// <param name="ApiVersion">API major.minor, e.g. <c>1.0</c>. Clients reject incompatible majors.</param>
/// <param name="GatewaySessionId">Identity of this gateway runtime. Changes on restart.</param>
/// <param name="AdapterInstanceId">Configured adapter instance, or null when no provider is configured.</param>
/// <param name="ProviderIds">Originating sources exposed by the adapter.</param>
/// <param name="CatalogRevision">Active catalog revision, or null when no catalog is loaded.</param>
/// <param name="Features">Supported optional features.</param>
/// <param name="Limits">Effective resource ceilings.</param>
public sealed record SystemInfo(
    string GatewayVersion,
    string ApiVersion,
    string GatewaySessionId,
    string? AdapterInstanceId,
    IReadOnlyList<string> ProviderIds,
    string? CatalogRevision,
    IReadOnlyList<string> Features,
    GatewayLimits Limits)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string> ProviderIds { get; init => field = Snapshot.List(value); } = Snapshot.List(ProviderIds);

    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string> Features { get; init => field = Snapshot.List(value); } = Snapshot.List(Features);
}

/// <summary>Effective resource ceilings advertised to clients (operations.md "Resource ceilings").</summary>
public sealed record GatewayLimits(
    int MaxSignalStreamsPerConnection,
    int MaxBatchItems,
    int MaxBatchDelayMs,
    int MaxIncomingReportBytes);

/// <summary>API version constants.</summary>
public static class ApiVersions
{
    /// <summary>Current API major version.</summary>
    public const int Major = 1;

    /// <summary>Current API minor version.</summary>
    public const int Minor = 0;

    /// <summary>Current API version string.</summary>
    public const string Current = "1.0";

    /// <summary>True when a server advertising <paramref name="apiVersion"/> is compatible with this client.</summary>
    public static bool IsCompatible(string? apiVersion)
    {
        if (string.IsNullOrEmpty(apiVersion))
        {
            return false;
        }

        var dot = apiVersion.IndexOf('.', StringComparison.Ordinal);
        var majorText = dot < 0 ? apiVersion : apiVersion[..dot];
        return int.TryParse(majorText, global::System.Globalization.NumberStyles.None, global::System.Globalization.CultureInfo.InvariantCulture, out var major) && major == Major;
    }
}
