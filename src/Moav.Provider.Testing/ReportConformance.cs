using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Moav.Contracts.Catalog;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Testing;

/// <summary>
/// Checks one report against the catalog: origin, definition, schema version, entity and the wire representation of every
/// declared signal value (contracts.md "Value semantics"). Absent and explicit null values are left to the schema.
/// </summary>
public static partial class ReportConformance
{
    /// <summary>Checks <paramref name="report"/>.</summary>
    /// <param name="catalog">Catalog of the provider that produced the report.</param>
    /// <param name="report">The report.</param>
    /// <param name="schemaValidator">
    /// Optional full JSON Schema validation, supplied by the caller's validator of choice. Returns a deterministic problem
    /// description, or null when the data is valid.
    /// </param>
    public static ConformanceResult Check(
        ProviderCatalog catalog, IncomingReport report, Func<SchemaDescriptor, JsonElement, string?>? schemaValidator = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(report);
        var found = new List<ConformanceDiagnostic>();
        void Add(string code, string message) => found.Add(new(code, report.ReportId, message));

        if (!catalog.Sources.Any(s => s.ProviderId == report.ProviderId))
        {
            Add("report.source.unknown", $"Source '{report.ProviderId}' is not in the catalog.");
        }

        var definition = catalog.Reports.FirstOrDefault(r => r.ProviderId == report.ProviderId && r.Id == report.ReportId);
        if (definition is null)
        {
            Add("report.definition.unknown", $"Source '{report.ProviderId}' declares no such report.");
            return new(found);
        }

        if (report.SchemaVersion != definition.SchemaVersion)
        {
            Add("report.schemaVersion.mismatch", $"Claims version {report.SchemaVersion}; the catalog declares {definition.SchemaVersion}.");
        }

        if (report.EntityId is null)
        {
            if (definition.EntityScoped)
            {
                Add("report.entity.required", "An entity-scoped report names no entity.");
            }
        }
        else if (!definition.EntityScoped)
        {
            Add("report.entity.unexpected", "A source-scoped report must not name an entity.");
        }
        else if (!catalog.Entities.Any(e => e.ProviderId == report.ProviderId && e.Id == report.EntityId))
        {
            Add("report.entity.unknown", $"Entity '{report.EntityId}' is not declared by '{report.ProviderId}'.");
        }

        var schema = catalog.Schemas.FirstOrDefault(s => s.SchemaId == definition.SchemaId && s.Version == definition.SchemaVersion);
        if (schemaValidator is not null && schema is not null && schemaValidator(schema, report.Data) is { } problem)
        {
            Add("report.schema.invalid", problem);
        }

        foreach (var signal in catalog.Signals.Where(s => s.ProviderId == report.ProviderId && s.ReportId == report.ReportId))
        {
            if (SignalPointer.Resolve(report.Data, signal.ValuePath) is { ValueKind: not JsonValueKind.Null } value &&
                !IsValid(signal, value))
            {
                Add("report.value.type", $"Signal '{signal.Id}' is not a valid {signal.ValueType} value.");
            }

            if (SignalPointer.Resolve(report.Data, signal.TimestampPath) is { ValueKind: not JsonValueKind.Null } time &&
                !IsTimestamp(time))
            {
                Add("report.timestamp.invalid", $"Signal '{signal.Id}' has a timestamp that is not UTC ISO 8601.");
            }
        }

        return new(found);
    }

    private static bool IsValid(SignalDescriptor signal, JsonElement value)
    {
        var number = value.ValueKind == JsonValueKind.Number;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : null;
        return signal.ValueType switch
        {
            LogicalValueType.Int32 => number && SignedInteger().IsMatch(value.GetRawText()) && value.TryGetInt32(out _),
            LogicalValueType.UInt32 => number && SignedInteger().IsMatch(value.GetRawText()) && value.TryGetUInt32(out _),
            LogicalValueType.Int64 => text is not null && SignedInteger().IsMatch(text) &&
                long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
            LogicalValueType.UInt64 => text is not null && SignedInteger().IsMatch(text) &&
                ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _),
            LogicalValueType.Decimal => text is not null && InvariantDecimal().IsMatch(text),
            LogicalValueType.Float32 => number && value.TryGetDouble(out var single) && float.IsFinite((float)single),
            LogicalValueType.Float64 => number && value.TryGetDouble(out var wide) && double.IsFinite(wide),
            LogicalValueType.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            LogicalValueType.String => text is not null,
            LogicalValueType.Timestamp => IsTimestamp(value),
            LogicalValueType.Enum => text is not null && signal.EnumValues?.Contains(text, StringComparer.Ordinal) == true,
            LogicalValueType.Array => value.ValueKind == JsonValueKind.Array,
            LogicalValueType.Object => value.ValueKind == JsonValueKind.Object,
            _ => false,
        };
    }

    private static bool IsTimestamp(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && UtcTimestamp.TryParse(value.GetString(), out _);

    [GeneratedRegex(@"^(0|-?[1-9][0-9]*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex SignedInteger();

    [GeneratedRegex(@"^-?(0|[1-9][0-9]*)(\.[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex InvariantDecimal();
}
