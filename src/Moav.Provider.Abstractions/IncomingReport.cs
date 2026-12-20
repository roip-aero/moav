using System.Text.Json;

namespace Moav.Provider.Abstractions;

/// <summary>
/// An immutable report produced by a provider and offered to the gateway. It deliberately has no receipt time, occurrence
/// reference, ingestion sequence or gateway session: the gateway stamps those on admission and never trusts providers for them.
/// </summary>
public sealed record IncomingReport
{
    /// <summary>Creates a report. <paramref name="data"/> is cloned so the report owns its payload independently of the source document.</summary>
    /// <param name="providerId">Originating source providerId.</param>
    /// <param name="entityId">Entity, required for entity-scoped reports.</param>
    /// <param name="reportId">Report definition ID.</param>
    /// <param name="schemaVersion">Schema version the payload claims to conform to.</param>
    /// <param name="data">Report payload. Must be a JSON object.</param>
    /// <param name="sourceTimestamp">Source time, if the source supplies one.</param>
    /// <param name="sourceSessionId">Source session, if the source supplies one.</param>
    /// <param name="observationId">Provider observation ID used for duplicate detection, if any.</param>
    public IncomingReport(
        string providerId,
        string? entityId,
        string reportId,
        int schemaVersion,
        JsonElement data,
        DateTimeOffset? sourceTimestamp = null,
        string? sourceSessionId = null,
        string? observationId = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerId);
        ArgumentException.ThrowIfNullOrEmpty(reportId);
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Report data must be a JSON object.", nameof(data));
        }

        ProviderId = providerId;
        EntityId = entityId;
        ReportId = reportId;
        SchemaVersion = schemaVersion;
        Data = data.Clone();
        SourceTimestamp = sourceTimestamp;
        SourceSessionId = sourceSessionId;
        ObservationId = observationId;
    }

    /// <summary>Originating source providerId.</summary>
    public string ProviderId { get; }

    /// <summary>Entity, or null for source-level reports.</summary>
    public string? EntityId { get; }

    /// <summary>Report definition ID.</summary>
    public string ReportId { get; }

    /// <summary>Claimed schema version.</summary>
    public int SchemaVersion { get; }

    /// <summary>Owned, immutable payload.</summary>
    public JsonElement Data { get; }

    /// <summary>Source time, or null when the source supplies none.</summary>
    public DateTimeOffset? SourceTimestamp { get; }

    /// <summary>Source session, or null.</summary>
    public string? SourceSessionId { get; }

    /// <summary>Provider observation ID, or null.</summary>
    public string? ObservationId { get; }
}
