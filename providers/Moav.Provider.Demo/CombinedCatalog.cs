using System.Security.Cryptography;
using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Provider.Abstractions;

namespace Moav.Provider.Demo;

internal static class CombinedCatalog
{
    public static async Task<ProviderCatalog> LoadAsync(DemoSource[] sources, CancellationToken token)
    {
        var parts = new List<ProviderCatalog>();
        var origins = new HashSet<string>(StringComparer.Ordinal);
        var resources = new HashSet<string>(StringComparer.Ordinal);
        var schemas = new Dictionary<(string, int), SchemaDescriptor>();

        foreach (var source in sources)
        {
            var part = await source.Metadata.LoadCatalogAsync(token).ConfigureAwait(false);
            if (part is null || part.Sources.Count != 1 || part.Reports.Count == 0 ||
                string.IsNullOrWhiteSpace(part.Revision) || string.IsNullOrWhiteSpace(part.Sources[0].Revision))
            {
                throw new InvalidDataException($"Missing standalone catalog for {source.Role}.");
            }

            var origin = part.Sources[0].ProviderId;
            var health = source.Health.Current.Sources;
            if (!ResourceId.IsValidNamespaced(origin) || !origins.Add(origin) ||
                health.Count != 1 || health[0].ProviderId != origin)
            {
                throw new InvalidDataException($"Invalid or repeated origin '{origin}'.");
            }

            var entities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entity in part.Entities)
            {
                if (entity.ProviderId != origin || !ResourceId.IsValidLocal(entity.Id) || !entities.Add(entity.Id))
                {
                    throw new InvalidDataException($"Invalid entity '{entity.Id}' for {origin}.");
                }
            }

            var localSchemas = new HashSet<(string, int)>();
            foreach (var schema in part.Schemas)
            {
                var key = (schema.SchemaId, schema.Version);
                if (!ResourceId.IsValidNamespaced(schema.SchemaId) || !localSchemas.Add(key) ||
                    (!schemas.TryAdd(key, schema) && !JsonElement.DeepEquals(schemas[key].Schema, schema.Schema)))
                {
                    throw new InvalidDataException($"Invalid or conflicting schema {key}.");
                }
            }

            var reports = new HashSet<string>(StringComparer.Ordinal);
            foreach (var report in part.Reports)
            {
                if (report.ProviderId != origin || !ResourceId.IsValidNamespaced(report.Id) || !resources.Add(report.Id) ||
                    !localSchemas.Contains((report.SchemaId, report.SchemaVersion)) || (report.EntityScoped && entities.Count == 0))
                {
                    throw new InvalidDataException($"Invalid or repeated report '{report.Id}' for {origin}.");
                }

                reports.Add(report.Id);
            }

            foreach (var signal in part.Signals)
            {
                if (signal.ProviderId != origin || !ResourceId.IsValidNamespaced(signal.Id) ||
                    !resources.Add(signal.Id) || !reports.Contains(signal.ReportId))
                {
                    throw new InvalidDataException($"Invalid or repeated signal '{signal.Id}' for {origin}.");
                }
            }

            foreach (var operation in part.Operations ?? [])
            {
                if (operation.ProviderId != origin || !ResourceId.IsValidNamespaced(operation.Id) ||
                    !resources.Add(operation.Id) || source.Operations is null ||
                    !localSchemas.Contains((operation.InputSchema.SchemaId, operation.InputSchema.Version)) ||
                    !localSchemas.Contains((operation.OutputSchema.SchemaId, operation.OutputSchema.Version)))
                {
                    throw new InvalidDataException($"Invalid or repeated operation '{operation.Id}' for {origin}.");
                }
            }

            parts.Add(part);
        }

        var identity = parts.Select((part, i) => new
        {
            sources[i].Role,
            part.Sources[0].ProviderId,
            part.Revision,
            SourceRevision = part.Sources[0].Revision,
        });
        var revision = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)));
        return new(revision, [.. parts.SelectMany(p => p.Sources)],
            [.. parts.SelectMany(p => p.Entities)], [.. parts.SelectMany(p => p.Reports)],
            [.. parts.SelectMany(p => p.Signals)], [.. schemas.Values],
            parts.Any(p => p.Operations is { Count: > 0 }) ? [.. parts.SelectMany(p => p.Operations ?? [])] : null);
    }
}
