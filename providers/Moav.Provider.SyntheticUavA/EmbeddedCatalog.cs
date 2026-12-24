using System.Text.Json;
using System.Text.Json.Serialization;
using Moav.Contracts.Catalog;
using Moav.Contracts.Serialization;
using Moav.Provider.Abstractions;

namespace Moav.Provider.SyntheticUavA;

/// <summary>
/// The provider catalog, loaded from a file or the shared fixture <c>contracts/fixtures/a-overview/catalog.json</c> and checked for the
/// shape this generator relies on. The gateway performs full catalog validation; this only guards the generator's assumptions.
/// </summary>
internal sealed class EmbeddedCatalog
{
    internal const string ResourceName = "Moav.Provider.SyntheticUavA.catalog.json";
    internal const string ExpectedProviderId = "demo.uav-a";
    internal const string ExpectedReportId = "a.overview";

    private static readonly JsonSerializerOptions Strict =
        new(MoavJson.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private static readonly Lazy<EmbeddedCatalog> Loaded = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    private EmbeddedCatalog(ProviderCatalog catalog, SourceDescriptor source, ReportDescriptor report)
    {
        Catalog = catalog;
        Source = source;
        Report = report;
        Entities = [.. catalog.Entities.Where(entity => entity.ProviderId == source.ProviderId)];
    }

    public static EmbeddedCatalog FromPath(string? path)
    {
        if (path is null)
        {
            return Loaded.Value;
        }

        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    public ProviderCatalog Catalog { get; }

    public SourceDescriptor Source { get; }

    public ReportDescriptor Report { get; }

    public IReadOnlyList<EntityDescriptor> Entities { get; }

    private static EmbeddedCatalog Load()
    {
        using var stream = typeof(EmbeddedCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded catalog resource '{ResourceName}' is missing.");
        return Read(stream);
    }

    private static EmbeddedCatalog Read(Stream stream)
    {
        using var document = JsonDocument.Parse(stream);
        var catalog = document.Deserialize<ProviderCatalog>(MoavJson.Options)
            ?? throw new InvalidOperationException("Synthetic catalog is empty.");
        if (catalog.Operations is { Count: > 0 })
        {
            // A catalog with operations is read strictly, so scripts, destinations or presentation metadata are refused
            // rather than silently ignored.
            catalog = document.Deserialize<ProviderCatalog>(Strict)!;
            if (catalog.Operations!.FirstOrDefault(o => o is null || !SyntheticOperations.IsAllowed(o.Id, o.Version)) is { } refused)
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
