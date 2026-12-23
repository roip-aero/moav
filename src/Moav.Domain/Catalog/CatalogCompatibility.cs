using System.Text.Json;
using Moav.Contracts.Catalog;

namespace Moav.Domain.Catalog;

/// <summary>Checks reused resource IDs across two structurally valid manifests.</summary>
public static class CatalogCompatibility
{
    /// <summary>Returns identity conflicts. Without history every descriptor is new.</summary>
    public static IReadOnlyList<string> Check(CatalogManifest? previous, CatalogManifest candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (previous is null)
        {
            return [];
        }

        var errors = new List<string>();
        if (previous.Schemas is not null && candidate.Schemas is not null)
        {
            var schemas = previous.Schemas.ToDictionary(s => (s.SchemaId, s.Version));
            foreach (var schema in candidate.Schemas)
            {
                if (schemas.TryGetValue((schema.SchemaId, schema.Version), out var original) &&
                    !JsonElement.DeepEquals(original.Schema, schema.Schema))
                {
                    errors.Add($"Schema '{schema.SchemaId}' v{schema.Version} changed definition and requires a new version.");
                }
            }
        }

        var reports = previous.Reports.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var signals = previous.Signals.ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var report in candidate.Reports)
        {
            if (signals.ContainsKey(report.Id) ||
                (reports.TryGetValue(report.Id, out var original) &&
                 (original.ProviderId != report.ProviderId || original.EntityScoped != report.EntityScoped)))
            {
                errors.Add($"Report '{report.Id}' changed resource kind, origin or scope and requires a new ID.");
            }
        }

        foreach (var signal in candidate.Signals)
        {
            if (reports.ContainsKey(signal.Id))
            {
                errors.Add($"Signal '{signal.Id}' reuses a report ID.");
            }
            else if (signals.TryGetValue(signal.Id, out var original) && Change(original, signal) is { } change)
            {
                errors.Add($"Signal '{signal.Id}' changed {change} and requires a new ID.");
            }
        }

        return errors;
    }

    private static string? Change(SignalDescriptor previous, SignalDescriptor candidate)
    {
        if (previous.ProviderId != candidate.ProviderId || previous.ReportId != candidate.ReportId)
        {
            return "ownership";
        }

        if (previous.Unit != candidate.Unit)
        {
            return "unit";
        }

        if (previous.ValueType != candidate.ValueType)
        {
            return "logical type";
        }

        // Symbols are the only enum semantics on the wire. Order carries no meaning.
        return previous.ValueType == LogicalValueType.Enum &&
            !(previous.EnumValues ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(candidate.EnumValues ?? [])
            ? "enum symbols"
            : null;
    }
}
