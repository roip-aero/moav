using System.Text.Json.Serialization;
using Moav.Contracts.Serialization;

namespace Moav.Contracts.System;

/// <summary>Latest operational state of an originating source.</summary>
public sealed record OriginHealth(string ProviderId, string Connectivity, string Activity, string? ReasonCode, DateTimeOffset ChangedAt);

/// <summary>Component status independent of the process readiness probe.</summary>
public sealed record ComponentHealth(string Provider, string History, string Requests);

/// <summary>Current operational health of the gateway and its sources.</summary>
public sealed record SystemHealth(string Status, ComponentHealth Components, IReadOnlyList<OriginHealth> Sources)
{
    public IReadOnlyList<OriginHealth> Sources { get; init => field = Snapshot.List(value); } = Snapshot.List(Sources);
}

/// <summary>Configured adapter and originating sources.</summary>
public sealed record ProviderStatus(string? AdapterInstanceId, IReadOnlyList<OriginHealth> Sources)
{
    public IReadOnlyList<OriginHealth> Sources { get; init => field = Snapshot.List(value); } = Snapshot.List(Sources);
}

/// <summary>Fixed ingestion counters.</summary>
public sealed record GatewayCounters(
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Accepted,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Rejected,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Duplicates,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long IdentityConflicts,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long OutOfOrder,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long DuplicateWindowEvictions);

/// <summary>Production counters reported by one synthetic source.</summary>
public sealed record OriginCounters(string ProviderId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Attempted,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Suppressed,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Emitted,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Duplicate,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Delayed,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long Malformed);

/// <summary>Operational counters without report contents.</summary>
public sealed record SystemDiagnostics(GatewayCounters Gateway, IReadOnlyList<OriginCounters> Sources)
{
    public IReadOnlyList<OriginCounters> Sources { get; init => field = Snapshot.List(value); } = Snapshot.List(Sources);
}
