using System.Collections.Frozen;
using Moav.Contracts.Catalog;
using Moav.Contracts.Identity;
using Moav.Domain.Extraction;

namespace Moav.Application.Catalog;

/// <summary>Extraction plan for one signal: its descriptor and prepared JSON Pointers.</summary>
public sealed record SignalPlan(SignalDescriptor Descriptor, JsonPointer ValuePointer, JsonPointer? TimestampPointer);

/// <summary>Prepared validation and extraction plan for one report definition.</summary>
public sealed record ReportPlan(ReportDescriptor Descriptor, ReportSchema Schema, IReadOnlyList<SignalPlan> Signals, string SourceRevision);

/// <summary>
/// An immutable, validated catalog with prepared schemas and extraction plans. Lookups are ordinal and scoped by origin.
/// </summary>
public sealed class CompiledCatalog
{
    private readonly FrozenDictionary<(string ProviderId, string ReportId), ReportPlan> reports;
    private readonly FrozenDictionary<(string ProviderId, string SignalId), SignalPlan> signals;
    private readonly FrozenSet<(string ProviderId, string EntityId)> entities;
    private readonly FrozenSet<string> sources;
    private readonly FrozenDictionary<(string ProviderId, string OperationId), OperationPlan> operations;

    internal CompiledCatalog(
        CatalogManifest manifest,
        IEnumerable<ReportPlan> reports,
        IEnumerable<(string ProviderId, string EntityId)> entities,
        IEnumerable<string> sources,
        IEnumerable<OperationPlan> operations)
    {
        Manifest = manifest;
        this.operations = operations.ToFrozenDictionary(o => (o.Descriptor.ProviderId, o.Descriptor.Id));
        var reportList = reports.ToList();
        this.reports = reportList.ToFrozenDictionary(r => (r.Descriptor.ProviderId, r.Descriptor.Id));
        signals = reportList.SelectMany(r => r.Signals).ToFrozenDictionary(s => (s.Descriptor.ProviderId, s.Descriptor.Id));
        this.entities = entities.ToFrozenSet();
        this.sources = sources.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>The published manifest, including schemas.</summary>
    public CatalogManifest Manifest { get; }

    /// <summary>Catalog revision.</summary>
    public string Revision => Manifest.Revision;

    /// <summary>Finds the plan for a report of an origin.</summary>
    public bool TryGetReport(string providerId, string reportId, out ReportPlan plan) =>
        reports.TryGetValue((providerId, reportId), out plan!);

    /// <summary>Finds a signal of an origin.</summary>
    public bool TryGetSignal(string providerId, string signalId, out SignalPlan plan) =>
        signals.TryGetValue((providerId, signalId), out plan!);

    /// <summary>Finds a registered operation of an origin.</summary>
    public bool TryGetOperation(string providerId, string operationId, out OperationPlan plan) =>
        operations.TryGetValue((providerId, operationId), out plan!);

    /// <summary>
    /// Checks a submission target against the operation's target policy and entity types. Returns null when allowed,
    /// otherwise the reason.
    /// </summary>
    public string? CheckOperationTarget(OperationPlan operation, string? entityId)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var target = operation.Descriptor.Target;
        if (entityId is null)
        {
            return target.Requirement == OperationTargetRequirement.Required ? "An entityId is required." : null;
        }

        if (target.Requirement == OperationTargetRequirement.None)
        {
            return "The operation does not address an entity.";
        }

        var entity = Manifest.Entities.FirstOrDefault(e => e.ProviderId == operation.Descriptor.ProviderId && e.Id == entityId);
        if (entity is null)
        {
            return "The entity is not declared by the source.";
        }

        return target.EntityTypes.Count > 0 && !target.EntityTypes.Contains(entity.EntityType!)
            ? "The entity type is not allowed."
            : null;
    }

    /// <summary>True when <paramref name="providerId"/> is a source declared by the catalog.</summary>
    public bool HasSource(string providerId) => sources.Contains(providerId);

    /// <summary>True when <paramref name="entityId"/> is declared by <paramref name="providerId"/>.</summary>
    public bool HasEntity(string providerId, string entityId) => entities.Contains((providerId, entityId));

    /// <summary>
    /// Checks that <paramref name="stream"/> names a declared signal stream: a known signal of the origin and, for
    /// entity-scoped reports, a declared entity of that origin (or no entity for source-level reports).
    /// Returns null when valid, otherwise an error code and detail.
    /// </summary>
    public (string Code, string Detail)? CheckSignalStream(StreamKey stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.IsValid)
        {
            return (Contracts.Errors.ErrorCodes.InvalidIdentifier, $"'{stream}' contains a malformed identifier.");
        }

        if (!TryGetSignal(stream.ProviderId, stream.Id, out var signal))
        {
            return (Contracts.Errors.ErrorCodes.UnknownStream, $"Signal '{stream.Id}' is not declared by '{stream.ProviderId}'.");
        }

        var report = reports[(stream.ProviderId, signal.Descriptor.ReportId)];
        if (report.Descriptor.EntityScoped)
        {
            if (stream.EntityId is null)
            {
                return (Contracts.Errors.ErrorCodes.AmbiguousTarget, $"Signal '{stream.Id}' is entity-scoped; an entityId is required.");
            }

            if (!HasEntity(stream.ProviderId, stream.EntityId))
            {
                return (Contracts.Errors.ErrorCodes.UnknownStream, $"Entity '{stream.EntityId}' is not declared by '{stream.ProviderId}'.");
            }
        }
        else if (stream.EntityId is not null)
        {
            return (Contracts.Errors.ErrorCodes.UnknownStream, $"Signal '{stream.Id}' is not entity-scoped; entityId must be omitted.");
        }

        return null;
    }
}
