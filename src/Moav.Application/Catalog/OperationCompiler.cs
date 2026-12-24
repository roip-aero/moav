using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Contracts.Serialization;

namespace Moav.Application.Catalog;

/// <summary>Validates operation descriptors and binds them to the catalog's prepared schemas.</summary>
internal static class OperationCompiler
{
    public static List<OperationPlan> Compile(
        Provider.Abstractions.ProviderCatalog catalog,
        Dictionary<(string, int), ReportSchema> schemas,
        HashSet<string> resourceIds,
        List<string> errors)
    {
        var plans = new List<OperationPlan>();
        var declaredSchemas = catalog.Schemas.Select(s => (s.SchemaId, s.Version)).ToHashSet();
        var groups = new Dictionary<(string, string), int>();
        foreach (var operation in catalog.Operations ?? [])
        {
            if (operation is null)
            {
                errors.Add("Catalog declares a null operation.");
                continue;
            }

            var start = errors.Count;
            var name = $"Operation '{operation.Id}'";
            var source = catalog.Sources.FirstOrDefault(s => s.ProviderId == operation.ProviderId);
            if (source is null)
            {
                errors.Add($"{name} references undeclared source '{operation.ProviderId}'.");
            }

            if (!ResourceId.IsValidNamespaced(operation.Id))
            {
                errors.Add($"Operation id '{operation.Id}' is malformed.");
            }
            else if (!resourceIds.Add(operation.Id))
            {
                errors.Add($"Identifier '{operation.Id}' is declared more than once.");
            }

            if (operation.Version < 1)
            {
                errors.Add($"{name} requires a positive version.");
            }

            if (string.IsNullOrWhiteSpace(operation.Description) || string.IsNullOrWhiteSpace(operation.Category))
            {
                errors.Add($"{name} requires a description and a category.");
            }

            if (!AreDistinctNames(operation.Capabilities))
            {
                errors.Add($"{name} has a blank or repeated capability.");
            }

            var input = Resolve(operation.InputSchema, "input");
            var output = Resolve(operation.OutputSchema, "output");
            CheckTimeout(name, operation.Timeout, errors);
            CheckTarget(name, operation, catalog.Entities, errors);
            CheckConcurrency(name, operation, groups, errors);

            if (errors.Count == start && input is not null && output is not null)
            {
                plans.Add(new OperationPlan(operation, input, output, source!.Revision, Fingerprint(operation, input, output)));
            }

            ReportSchema? Resolve(OperationSchemaReference? reference, string role)
            {
                if (reference is null || !declaredSchemas.Contains((reference.SchemaId, reference.Version)))
                {
                    errors.Add($"{name} references missing {role} schema '{reference?.SchemaId}' v{reference?.Version}.");
                    return null;
                }

                // A declared schema that failed preparation has already been reported.
                return schemas.GetValueOrDefault((reference.SchemaId, reference.Version));
            }
        }

        return plans;
    }

    private static void CheckTimeout(string name, OperationTimeout? timeout, List<string> errors)
    {
        if (timeout is null || timeout.MinimumMs < 1 || timeout.DefaultMs < timeout.MinimumMs ||
            timeout.MaximumMs < timeout.DefaultMs || timeout.MaximumMs > OperationTimeout.CeilingMs)
        {
            errors.Add($"{name} has an invalid timeout range; it requires 0 < minimumMs <= defaultMs <= maximumMs <= {OperationTimeout.CeilingMs}.");
        }
    }

    private static void CheckTarget(string name, OperationDescriptor operation, IReadOnlyList<EntityDescriptor> entities, List<string> errors)
    {
        var target = operation.Target;
        if (target is null || !Enum.IsDefined(target.Requirement))
        {
            errors.Add($"{name} has an unsupported target definition: a requirement of none, optional or required is needed.");
            return;
        }

        var owned = entities.Where(e => e.ProviderId == operation.ProviderId).ToList();
        var problem =
            target.Requirement == OperationTargetRequirement.None && target.EntityTypes.Count > 0 ? "target 'none' cannot restrict entity types"
            : !AreDistinctNames(target.EntityTypes) ? "an entity type is blank or repeated"
            : target.EntityTypes.FirstOrDefault(t => owned.All(e => e.EntityType != t)) is { } unknown ? $"no entity of its source has type '{unknown}'"
            : target.Requirement == OperationTargetRequirement.Required && owned.Count == 0 ? "its source declares no entity"
            : null;
        if (problem is not null)
        {
            errors.Add($"{name} has an unsupported target definition: {problem}.");
        }
    }

    private static void CheckConcurrency(string name, OperationDescriptor operation, Dictionary<(string, string), int> groups, List<string> errors)
    {
        if (operation.Concurrency is not { } concurrency)
        {
            return;
        }

        if (concurrency.Limit is < 1 or > OperationConcurrency.MaximumLimit)
        {
            errors.Add($"{name} concurrency limit must be between 1 and {OperationConcurrency.MaximumLimit}.");
        }

        if (concurrency.Group is not { } group)
        {
            return;
        }

        if (!ResourceId.IsValidLocal(group))
        {
            errors.Add($"{name} concurrency group '{group}' is malformed.");
        }
        else if (!groups.TryAdd((operation.ProviderId, group), concurrency.Limit) && groups[(operation.ProviderId, group)] != concurrency.Limit)
        {
            errors.Add($"{name} declares a different limit than other members of concurrency group '{group}'.");
        }
    }

    private static bool AreDistinctNames(IReadOnlyList<string> names) =>
        names.All(n => !string.IsNullOrWhiteSpace(n)) && names.Distinct(StringComparer.Ordinal).Count() == names.Count;

    private static string Fingerprint(OperationDescriptor operation, ReportSchema input, ReportSchema output)
    {
        var text = string.Join('\n', JsonSerializer.Serialize(operation, MoavJson.Options), input.Document.GetRawText(), output.Document.GetRawText());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
