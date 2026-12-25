using Moav.Provider.Abstractions;

namespace Moav.Application.Catalog;

/// <summary>Catalog ceilings enforced during preparation (operations.md "Resource ceilings").</summary>
public sealed record CatalogLimits
{
    /// <summary>Default largest number of declared entities.</summary>
    public const int DefaultMaxEntities = 100;

    /// <summary>Default largest number of active stream identities.</summary>
    public const int DefaultMaxStreamIdentities = 100_000;

    /// <summary>The default ceilings.</summary>
    public static CatalogLimits Default { get; } = new();

    /// <summary>Largest number of declared entities.</summary>
    public int MaxEntities { get; init; } = DefaultMaxEntities;

    /// <summary>
    /// Largest number of stream identities <c>(providerId, entityId or absent, signalId or reportId)</c> the catalog can
    /// activate. A report or signal of an entity-scoped report counts once per entity of its source; any other counts once.
    /// </summary>
    public int MaxStreamIdentities { get; init; } = DefaultMaxStreamIdentities;

    /// <summary>One error per exceeded ceiling; empty when the catalog is within both.</summary>
    internal List<string> Check(ProviderCatalog catalog)
    {
        var errors = new List<string>();
        if (catalog.Entities.Count > MaxEntities)
        {
            errors.Add($"Catalog declares {catalog.Entities.Count} entities, above the entity limit of {MaxEntities} (Gateway:MaxEntities).");
        }

        var streams = CountStreamIdentities(catalog);
        if (streams > MaxStreamIdentities)
        {
            errors.Add($"Catalog declares {streams} active stream identities, above the stream identity limit of {MaxStreamIdentities} (Gateway:MaxStreamIdentities).");
        }

        return errors;
    }

    // Malformed or dangling declarations are reported by the compiler; here they only must not make counting throw.
    private static long CountStreamIdentities(ProviderCatalog catalog)
    {
        var entities = catalog.Entities
            .GroupBy(e => e.ProviderId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Id).Distinct(StringComparer.Ordinal).LongCount(), StringComparer.Ordinal);
        var scoped = catalog.Reports.Where(r => r.EntityScoped).Select(r => (r.ProviderId, r.Id)).ToHashSet();

        long Streams(string providerId, string reportId) =>
            scoped.Contains((providerId, reportId)) ? entities.GetValueOrDefault(providerId) : 1;

        return catalog.Reports.Sum(r => Streams(r.ProviderId, r.Id)) + catalog.Signals.Sum(s => Streams(s.ProviderId, s.ReportId));
    }
}
