using System.Text.Json;
using System.Text.Json.Serialization;
using Moav.Contracts.Quality;
using Moav.Contracts.Serialization;

namespace Moav.Contracts.Observations;

/// <summary>Original admission coordinates of state restored at the new runtime's sequence-zero boundary.</summary>
public sealed record RestoredFrom(string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long IngestionSequence);

/// <summary>
/// One admitted report occurrence as delivered by the gateway. Gateway-stamped fields (receipt time, occurrence reference,
/// ingestion sequence, gateway session) are assigned on admission and never taken from providers.
/// </summary>
public sealed record ReportObservation(
    string ProviderId,
    string? EntityId,
    string ReportId,
    string CatalogRevision,
    int SchemaVersion,
    string? SourceSessionId,
    string? ObservationId,
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long IngestionSequence,
    string ObservationRef,
    DateTimeOffset? SourceTimestamp,
    DateTimeOffset ReceivedTimestamp,
    JsonElement Data,
    Validity Validity,
    ObservationFlags Flags)
{
    /// <summary>Historical admission, omitted for live observations.</summary>
    public RestoredFrom? RestoredFrom { get; init; }

    /// <summary>Immutable snapshot.</summary>
    public JsonElement Data { get; init => field = Snapshot.Json(value); } = Snapshot.Json(Data);
}

/// <summary>
/// One measurement extracted from a report occurrence. Explicit null and absence stay distinct on the wire:
/// <see cref="Availability.Present"/> carries the value, <see cref="Availability.Null"/> carries <c>"value": null</c>
/// (a <see cref="JsonElement"/> of kind <see cref="JsonValueKind.Null"/>), and <see cref="Availability.Absent"/> omits
/// <c>value</c> entirely (C# null).
/// </summary>
/// <param name="ProviderId">Originating source.</param>
/// <param name="EntityId">Entity, if the report is entity-scoped.</param>
/// <param name="SignalId">Signal ID.</param>
/// <param name="ReportId">Owning report ID.</param>
/// <param name="ObservationRef">Reference to the parent report occurrence.</param>
/// <param name="CatalogRevision">Catalog revision used at validation.</param>
/// <param name="GatewaySessionId">Gateway runtime session that admitted the parent.</param>
/// <param name="IngestionSequence">Per-runtime monotonic admission order of the parent (decimal string on the wire).</param>
/// <param name="SourceTimestamp">Source time, if supplied.</param>
/// <param name="ReceivedTimestamp">Gateway receipt time.</param>
/// <param name="EffectiveTimestamp">Source time, or receipt time when source time is unavailable.</param>
/// <param name="Value">Logical value in its wire representation; a JSON null element for explicit null; C# null when absent.</param>
/// <param name="Availability">Present, explicit null or absent.</param>
/// <param name="Validity">Schema validity of the parent report.</param>
/// <param name="Flags">Quality flags.</param>
public sealed record SignalObservation(
    string ProviderId,
    string? EntityId,
    string SignalId,
    string ReportId,
    string ObservationRef,
    string CatalogRevision,
    string GatewaySessionId,
    [property: JsonConverter(typeof(Int64StringJsonConverter))] long IngestionSequence,
    DateTimeOffset? SourceTimestamp,
    DateTimeOffset ReceivedTimestamp,
    DateTimeOffset EffectiveTimestamp,
    JsonElement? Value,
    Availability Availability,
    Validity Validity,
    ObservationFlags Flags)
{
    /// <summary>Historical admission, omitted for live observations.</summary>
    public RestoredFrom? RestoredFrom { get; init; }

    /// <summary>Immutable snapshot.</summary>
    [JsonConverter(typeof(NullPreservingJsonElementConverter))]
    public JsonElement? Value { get; init => field = Snapshot.OptionalJson(value); } = Snapshot.OptionalJson(Value);
}

/// <summary>
/// Current state of one signal stream: latest eligible observation, last valid measurement and freshness.
/// </summary>
/// <param name="ProviderId">Originating source.</param>
/// <param name="EntityId">Entity, if any.</param>
/// <param name="SignalId">Signal ID.</param>
/// <param name="Latest">Latest eligible observation, or null when never received.</param>
/// <param name="LastValid">Last observation with a present, valid value. Retained when a newer explicit null arrives.</param>
/// <param name="Freshness">Freshness at <paramref name="EvaluatedAt"/>.</param>
/// <param name="EvaluatedAt">Gateway time at which freshness was computed.</param>
public sealed record CurrentSignalState(
    string ProviderId,
    string? EntityId,
    string SignalId,
    SignalObservation? Latest,
    SignalObservation? LastValid,
    Freshness Freshness,
    DateTimeOffset EvaluatedAt);
