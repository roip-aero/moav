using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.System;
using Moav.Domain.Catalog;
using Moav.Domain.Extraction;
using Moav.Provider.Abstractions;

namespace Moav.Application.Catalog;

/// <summary>Thrown when a provider catalog cannot be published. Every problem found is listed.</summary>
public sealed class CatalogValidationException : Exception
{
    /// <summary>Creates the exception.</summary>
    public CatalogValidationException(IReadOnlyList<string> errors)
        : base($"Catalog validation failed with {errors?.Count ?? 0} error(s): {string.Join("; ", errors ?? [])}") =>
        Errors = errors ?? [];

    /// <summary>Creates the exception.</summary>
    public CatalogValidationException()
        : this([])
    {
    }

    /// <summary>Creates the exception.</summary>
    public CatalogValidationException(string message)
        : this([message])
    {
    }

    /// <summary>Creates the exception.</summary>
    public CatalogValidationException(string message, Exception innerException)
        : base(message, innerException) => Errors = [message];

    /// <summary>Validation errors.</summary>
    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// Validates a provider catalog and prepares schemas and extraction plans before readiness (simulation.md "Composition
/// rules" 2). Rejects collisions, dangling references, malformed identifiers and invalid paths. Never renames or overwrites.
/// </summary>
public static class CatalogCompiler
{
    /// <summary>
    /// Compiles <paramref name="catalog"/> or throws <see cref="CatalogValidationException"/> listing every problem. A catalog
    /// above the <paramref name="limits"/> (default <see cref="CatalogLimits.Default"/>) is refused before any preparation.
    /// </summary>
    public static CompiledCatalog Compile(ProviderCatalog catalog, string adapterInstanceId, int maxSchemaDepth = 32, CatalogManifest? previous = null,
        CatalogLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        // Refuse an oversized catalog before paying for schema preparation.
        var exceeded = (limits ?? CatalogLimits.Default).Check(catalog);
        if (exceeded.Count > 0)
        {
            throw new CatalogValidationException(exceeded);
        }

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(catalog.Revision))
        {
            errors.Add("Catalog revision is required.");
        }

        if (catalog.Sources.Count == 0)
        {
            errors.Add("Catalog declares no source.");
        }

        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in catalog.Sources)
        {
            if (string.IsNullOrWhiteSpace(source.Revision))
            {
                errors.Add($"Source '{source.ProviderId}' requires a revision.");
            }

            if (!ResourceId.IsValidNamespaced(source.ProviderId))
            {
                errors.Add($"Source providerId '{source.ProviderId}' is malformed.");
            }
            else if (!sources.Add(source.ProviderId))
            {
                errors.Add($"Source '{source.ProviderId}' is declared more than once.");
            }
        }

        void CheckOrigin(string kind, string id, string providerId)
        {
            if (!sources.Contains(providerId))
            {
                errors.Add($"{kind} '{id}' references undeclared source '{providerId}'.");
            }
        }

        var entities = new HashSet<(string, string)>();
        foreach (var entity in catalog.Entities)
        {
            CheckOrigin("Entity", entity.Id, entity.ProviderId);
            if (!ResourceId.IsValidLocal(entity.Id))
            {
                errors.Add($"Entity id '{entity.Id}' of '{entity.ProviderId}' is malformed.");
            }
            else if (!entities.Add((entity.ProviderId, entity.Id)))
            {
                errors.Add($"Entity '{entity.Id}' is declared more than once by '{entity.ProviderId}'.");
            }
        }

        var schemas = new Dictionary<(string, int), ReportSchema>();
        foreach (var schema in catalog.Schemas)
        {
            if (!ResourceId.IsValidNamespaced(schema.SchemaId))
            {
                errors.Add($"Schema id '{schema.SchemaId}' is malformed.");
                continue;
            }

            if (schemas.ContainsKey((schema.SchemaId, schema.Version)))
            {
                errors.Add($"Schema '{schema.SchemaId}' v{schema.Version} is declared more than once.");
                continue;
            }

            if (ReportSchema.TryPrepare(schema.SchemaId, schema.Version, schema.Schema, maxSchemaDepth, errors) is { } prepared)
            {
                schemas.Add((schema.SchemaId, schema.Version), prepared);
            }
        }

        // Resource IDs are globally unique within the catalog across reports and signals so a combined catalog can never
        // silently shadow one origin's definition with another's.
        var resourceIds = new HashSet<string>(StringComparer.Ordinal);
        var reports = new Dictionary<(string, string), (ReportDescriptor Descriptor, ReportSchema? Schema, List<SignalPlan> Signals)>();
        foreach (var report in catalog.Reports)
        {
            CheckOrigin("Report", report.Id, report.ProviderId);
            if (!ResourceId.IsValidNamespaced(report.Id))
            {
                errors.Add($"Report id '{report.Id}' is malformed.");
                continue;
            }

            if (!resourceIds.Add(report.Id))
            {
                errors.Add($"Identifier '{report.Id}' is declared more than once.");
                continue;
            }

            if (!schemas.TryGetValue((report.SchemaId, report.SchemaVersion), out var schema))
            {
                errors.Add($"Report '{report.Id}' references missing schema '{report.SchemaId}' v{report.SchemaVersion}.");
            }

            reports.Add((report.ProviderId, report.Id), (report, schema, []));
        }

        foreach (var signal in catalog.Signals)
        {
            CheckOrigin("Signal", signal.Id, signal.ProviderId);
            if (!ResourceId.IsValidNamespaced(signal.Id))
            {
                errors.Add($"Signal id '{signal.Id}' is malformed.");
                continue;
            }

            if (!resourceIds.Add(signal.Id))
            {
                errors.Add($"Identifier '{signal.Id}' is declared more than once.");
                continue;
            }

            if (!reports.TryGetValue((signal.ProviderId, signal.ReportId), out var owner))
            {
                errors.Add($"Signal '{signal.Id}' references missing report '{signal.ReportId}' of '{signal.ProviderId}'.");
                continue;
            }

            if (ParseSignalPath(signal.ValuePath) is not { } valuePointer)
            {
                errors.Add($"Signal '{signal.Id}' has an invalid valuePath '{signal.ValuePath}'.");
                continue;
            }

            var timestampPointer = ParseSignalPath(signal.TimestampPath);
            if (signal.TimestampPath is not null && timestampPointer is null)
            {
                errors.Add($"Signal '{signal.Id}' has an invalid timestampPath '{signal.TimestampPath}'.");
                continue;
            }

            if (signal.ValueType == LogicalValueType.Enum && (signal.EnumValues is null || signal.EnumValues.Count == 0))
            {
                errors.Add($"Enum signal '{signal.Id}' declares no enumValues.");
            }

            if (signal.ExpectedRange is { } range &&
                (!double.IsFinite(range.Minimum.GetValueOrDefault()) || !double.IsFinite(range.Maximum.GetValueOrDefault())))
            {
                errors.Add($"Signal '{signal.Id}' expectedRange bounds must be finite when specified.");
            }

            if (signal.StaleAfterMs is <= 0 || signal.ExpectedIntervalMs is <= 0)
            {
                errors.Add($"Signal '{signal.Id}' has a non-positive interval or staleness threshold.");
            }

            // Resolve both paths against the owning schema so impossible or type-incompatible paths fail readiness.
            if (owner.Schema is { } ownerSchema)
            {
                if (SchemaPathChecker.CheckValue(ownerSchema.Document, valuePointer, signal, maxSchemaDepth) is { } valueProblem)
                {
                    errors.Add($"Signal '{signal.Id}' valuePath '{signal.ValuePath}' does not match schema '{ownerSchema.SchemaId}' v{ownerSchema.Version}: {valueProblem}.");
                }

                if (timestampPointer is not null && SchemaPathChecker.CheckTimestamp(ownerSchema.Document, timestampPointer, maxSchemaDepth) is { } timestampProblem)
                {
                    errors.Add($"Signal '{signal.Id}' timestampPath '{signal.TimestampPath}' does not match schema '{ownerSchema.SchemaId}' v{ownerSchema.Version}: {timestampProblem}.");
                }
            }

            owner.Signals.Add(new SignalPlan(signal, valuePointer, timestampPointer));
        }

        var operations = OperationCompiler.Compile(catalog, schemas, resourceIds, errors);

        if (errors.Count > 0)
        {
            throw new CatalogValidationException(errors);
        }

        var manifest = new CatalogManifest(
            ApiVersions.Current,
            catalog.Revision,
            adapterInstanceId,
            catalog.Sources,
            catalog.Entities,
            catalog.Reports,
            catalog.Signals,
            catalog.Schemas,
            catalog.Operations);
        var conflicts = CatalogCompatibility.Check(previous, manifest);
        if (conflicts.Count > 0)
        {
            throw new CatalogValidationException(conflicts);
        }

        var revisions = catalog.Sources.ToDictionary(s => s.ProviderId, s => s.Revision, StringComparer.Ordinal);
        var plans = reports.Values.Select(r => new ReportPlan(
            r.Descriptor, r.Schema!, r.Signals.AsReadOnly(), revisions[r.Descriptor.ProviderId]));
        return new CompiledCatalog(manifest, plans, entities, sources, operations);
    }

    private static JsonPointer? ParseSignalPath(string? path) =>
        JsonPointer.TryParse(path, out var pointer) && pointer!.Tokens.Length > 0 && !pointer.Tokens.Contains("*")
            ? pointer
            : null;
}
