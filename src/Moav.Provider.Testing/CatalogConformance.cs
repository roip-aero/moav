using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Testing;

/// <summary>
/// Structural catalog checks: identifiers, revisions, unique resources, resolvable references and signal definitions.
/// It does not compile JSON Schemas or check paths against them; the gateway does that before readiness.
/// </summary>
public static class CatalogConformance
{
    /// <summary>Checks <paramref name="catalog"/>.</summary>
    public static ConformanceResult Check(ProviderCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var found = new List<ConformanceDiagnostic>();
        void Add(string code, string subject, string message) => found.Add(new(code, subject, message));

        void Identifier(bool valid, string kind, string id)
        {
            if (!valid)
            {
                Add("catalog.id.invalid", id, $"{kind} identifier is malformed.");
            }
        }

        if (string.IsNullOrWhiteSpace(catalog.Revision))
        {
            Add("catalog.revision.missing", "catalog", "Catalog revision is required.");
        }

        if (catalog.Sources.Count == 0)
        {
            Add("catalog.source.none", "catalog", "Catalog declares no source.");
        }

        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in catalog.Sources)
        {
            Identifier(ResourceId.IsValidNamespaced(source.ProviderId), "Source", source.ProviderId);
            if (string.IsNullOrWhiteSpace(source.Revision))
            {
                Add("catalog.source.revision.missing", source.ProviderId, "Source revision is required.");
            }

            if (!sources.Add(source.ProviderId))
            {
                Add("catalog.source.duplicate", source.ProviderId, "Source is declared more than once.");
            }
        }

        void Origin(string id, string providerId)
        {
            if (!sources.Contains(providerId))
            {
                Add("catalog.origin.unknown", id, $"References undeclared source '{providerId}'.");
            }
        }

        var entities = new HashSet<(string, string)>();
        foreach (var entity in catalog.Entities)
        {
            Origin(entity.Id, entity.ProviderId);
            Identifier(ResourceId.IsValidLocal(entity.Id), "Entity", entity.Id);
            if (!entities.Add((entity.ProviderId, entity.Id)))
            {
                Add("catalog.entity.duplicate", entity.Id, $"Entity is declared more than once by '{entity.ProviderId}'.");
            }
        }

        var schemas = new HashSet<(string, int)>();
        foreach (var schema in catalog.Schemas)
        {
            Identifier(ResourceId.IsValidNamespaced(schema.SchemaId), "Schema", schema.SchemaId);
            if (!schemas.Add((schema.SchemaId, schema.Version)))
            {
                Add("catalog.schema.duplicate", schema.SchemaId, $"Schema version {schema.Version} is declared more than once.");
            }
        }

        void Schema(string subject, string schemaId, int version)
        {
            if (!schemas.Contains((schemaId, version)))
            {
                Add("catalog.schema.missing", subject, $"References missing schema '{schemaId}' version {version}.");
            }
        }

        var resources = new HashSet<string>(StringComparer.Ordinal);
        void Resource(string kind, string id)
        {
            Identifier(ResourceId.IsValidNamespaced(id), kind, id);
            if (!resources.Add(id))
            {
                Add("catalog.resource.duplicate", id, "Identifier is declared more than once.");
            }
        }

        foreach (var report in catalog.Reports)
        {
            Origin(report.Id, report.ProviderId);
            Resource("Report", report.Id);
            Schema(report.Id, report.SchemaId, report.SchemaVersion);
        }

        foreach (var signal in catalog.Signals)
        {
            Origin(signal.Id, signal.ProviderId);
            Resource("Signal", signal.Id);
            if (!catalog.Reports.Any(r => r.ProviderId == signal.ProviderId && r.Id == signal.ReportId))
            {
                Add("catalog.signal.report.missing", signal.Id, $"References missing report '{signal.ReportId}'.");
            }

            if (SignalPointer.Parse(signal.ValuePath) is null)
            {
                Add("catalog.signal.path.invalid", signal.Id, $"valuePath '{signal.ValuePath}' is not a usable JSON Pointer.");
            }

            if (signal.TimestampPath is not null && SignalPointer.Parse(signal.TimestampPath) is null)
            {
                Add("catalog.signal.path.invalid", signal.Id, $"timestampPath '{signal.TimestampPath}' is not a usable JSON Pointer.");
            }

            if (signal.ValueType == LogicalValueType.Enum && signal.EnumValues is not { Count: > 0 })
            {
                Add("catalog.signal.enum.empty", signal.Id, "Enum signal declares no enumValues.");
            }

            if (signal.StaleAfterMs is <= 0 || signal.ExpectedIntervalMs is <= 0)
            {
                Add("catalog.signal.interval.invalid", signal.Id, "Intervals and staleness thresholds must be positive.");
            }

            if (signal.ExpectedRange is { } range &&
                (!double.IsFinite(range.Minimum ?? 0) || !double.IsFinite(range.Maximum ?? 0)))
            {
                Add("catalog.signal.range.invalid", signal.Id, "Expected range bounds must be finite.");
            }
        }

        foreach (var operation in catalog.Operations ?? [])
        {
            Origin(operation.Id, operation.ProviderId);
            Resource("Operation", operation.Id);
            Schema(operation.Id, operation.InputSchema.SchemaId, operation.InputSchema.Version);
            Schema(operation.Id, operation.OutputSchema.SchemaId, operation.OutputSchema.Version);
        }

        return new(found);
    }
}
