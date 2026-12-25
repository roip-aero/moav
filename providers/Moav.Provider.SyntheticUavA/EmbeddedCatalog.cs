using System.Text.Json;
using System.Text.Json.Serialization;
using Moav.Contracts.Catalog;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;
using Moav.Simulation.Generators;

namespace Moav.Provider.SyntheticUavA;

/// <summary>
/// The provider catalog, loaded from a file or the shared fixture <c>contracts/fixtures/a-overview/catalog.json</c> and checked for the
/// shape this generator relies on. The gateway performs full catalog validation; this only guards the generator's assumptions.
/// </summary>
internal sealed class EmbeddedCatalog
{
    internal const string ResourceName = "Moav.Provider.SyntheticUavA.catalog.json";
    internal const string SimulationResourceName = "Moav.Provider.SyntheticUavA.simulation-catalog.json";
    internal const string ExpectedProviderId = "demo.uav-a";
    internal const string ExpectedReportId = "a.overview";

    private static readonly JsonSerializerOptions Strict =
        new(MoavJson.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private static readonly Lazy<EmbeddedCatalog> Fixture =
        new(() => Load(ResourceName, simulation: false), LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<EmbeddedCatalog> Simulation =
        new(() => Load(SimulationResourceName, simulation: true), LazyThreadSafetyMode.ExecutionAndPublication);

    private EmbeddedCatalog(ProviderCatalog catalog, SourceDescriptor source, ReportDescriptor report)
    {
        Catalog = catalog;
        Source = source;
        Report = report;
        Entities = [.. catalog.Entities.Where(entity => entity.ProviderId == source.ProviderId)];
    }

    public static EmbeddedCatalog FromPath(string? path, SyntheticUavADataset dataset)
    {
        var simulation = dataset == SyntheticUavADataset.Simulation;
        if (path is null)
        {
            return (simulation ? Simulation : Fixture).Value;
        }

        using var stream = File.OpenRead(path);
        return Read(stream, simulation);
    }

    /// <summary>Refuses a catalog that does not declare the entities and report versions the dataset produces.</summary>
    public void EnsureDescribes(DatasetDefinition definition)
    {
        foreach (var entity in definition.Entities)
        {
            if (!Entities.Any(e => e.Id == entity.Id))
            {
                throw Invalid($"dataset entity '{entity.Id}' is required");
            }

            foreach (var report in entity.Reports)
            {
                if (!Catalog.Reports.Any(r => r.Id == report.Id && r.SchemaVersion == report.SchemaVersion))
                {
                    throw Invalid($"dataset report '{report.Id}' version {report.SchemaVersion} is required");
                }
            }
        }
    }

    public ProviderCatalog Catalog { get; }

    public SourceDescriptor Source { get; }

    public ReportDescriptor Report { get; }

    public IReadOnlyList<EntityDescriptor> Entities { get; }

    private static EmbeddedCatalog Load(string resourceName, bool simulation)
    {
        using var stream = typeof(EmbeddedCatalog).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded catalog resource '{resourceName}' is missing.");
        return Read(stream, simulation);
    }

    private static EmbeddedCatalog Read(Stream stream, bool simulation)
    {
        using var document = JsonDocument.Parse(stream);
        var catalog = document.Deserialize<ProviderCatalog>(MoavJson.Options)
            ?? throw new InvalidOperationException("Synthetic catalog is empty.");
        if (catalog.Operations is { Count: > 0 })
        {
            // A catalog with operations is read strictly, so scripts, destinations or presentation metadata are refused
            // rather than silently ignored.
            catalog = document.Deserialize<ProviderCatalog>(Strict)!;
            if (catalog.Operations!.FirstOrDefault(o => o is null || !(SyntheticOperations.IsAllowed(o.Id, o.Version)
                    || (simulation && SimulationOperations.IsAllowed(o.Id, o.Version)))) is { } refused)
            {
                throw Invalid($"operation '{refused.Id}' version {refused.Version} is not an allowlisted synthetic operation");
            }
        }

        var source = catalog.Sources.Count == 1 && catalog.Sources[0].ProviderId == ExpectedProviderId
            ? catalog.Sources[0]
            : throw Invalid($"exactly one source '{ExpectedProviderId}' is required");
        var report = catalog.Reports.SingleOrDefault(r => r.ProviderId == source.ProviderId && r.Id == ExpectedReportId)
            ?? throw Invalid($"report '{ExpectedReportId}' is required");
        if (!report.EntityScoped)
        {
            throw Invalid($"report '{ExpectedReportId}' must be entity-scoped");
        }

        if (!catalog.Schemas.Any(s => s.SchemaId == report.SchemaId && s.Version == report.SchemaVersion))
        {
            throw Invalid($"schema '{report.SchemaId}' version {report.SchemaVersion} is required");
        }

        var loaded = new EmbeddedCatalog(catalog, source, report);
        return loaded.Entities.Count > 0 ? loaded : throw Invalid("at least one entity is required");
    }

    private static InvalidOperationException Invalid(string reason) =>
        new($"Synthetic UAV A catalog is not usable: {reason}.");
}
