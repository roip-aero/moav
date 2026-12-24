using Moav.Contracts.Catalog;
using Moav.Contracts.History;
using Moav.Contracts.Identity;

namespace Moav.Examples.Console;

/// <summary>The streams the walkthrough reads, all taken from the discovered catalog.</summary>
public sealed record StreamSelection(
    ReportDescriptor Report,
    IReadOnlyList<SignalDescriptor> Signals,
    IReadOnlyList<string?> EntityIds)
{
    public IReadOnlyList<StreamKey> SignalStreams =>
        [.. EntityIds.SelectMany(entity => Signals.Select(signal => new StreamKey(Report.ProviderId, entity, signal.Id)))];

    public IReadOnlyList<ReportKey> ReportStreams =>
        [.. EntityIds.Select(entity => new ReportKey(Report.ProviderId, entity, Report.Id))];
}

/// <summary>Chooses streams and operations by what descriptors declare, never by their names.</summary>
public static class Selection
{
    /// <summary>The report that owns the first numeric signal, with all of its signals.</summary>
    public static StreamSelection SelectStreams(CatalogManifest catalog, int maxEntities)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var numeric = catalog.Signals.FirstOrDefault(signal => signal.ValueType is
            LogicalValueType.Int32 or LogicalValueType.UInt32 or LogicalValueType.Int64 or LogicalValueType.UInt64 or
            LogicalValueType.Float32 or LogicalValueType.Float64 or LogicalValueType.Decimal)
            ?? throw new InvalidOperationException("The catalog declares no numeric signal.");
        var report = catalog.Reports.First(r => r.ProviderId == numeric.ProviderId && r.Id == numeric.ReportId);
        IReadOnlyList<string?> entities = report.EntityScoped
            ? [.. catalog.Entities.Where(e => e.ProviderId == report.ProviderId).Take(maxEntities).Select(e => e.Id)]
            : [null];
        return entities.Count == 0
            ? throw new InvalidOperationException("The selected report needs an entity and the source declares none.")
            : new(report, [.. catalog.Signals.Where(s => s.ProviderId == report.ProviderId && s.ReportId == report.Id)], entities);
    }

    /// <summary>The first operation of the source with the capability, and the entity to address when one is required.</summary>
    public static (OperationDescriptor Operation, string? EntityId) SelectOperation(
        CatalogManifest catalog, IReadOnlyList<OperationDescriptor> operations, string providerId, string capability)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var operation = operations.FirstOrDefault(o => o.ProviderId == providerId && o.Capabilities.Contains(capability))
            ?? throw new InvalidOperationException($"The source offers no operation with capability '{capability}'.");
        if (operation.Target.Requirement != OperationTargetRequirement.Required)
        {
            return (operation, null);
        }

        var allowed = operation.Target.EntityTypes;
        var entity = catalog.Entities.FirstOrDefault(e =>
            e.ProviderId == providerId && (allowed.Count == 0 || (e.EntityType is { } type && allowed.Contains(type))))
            ?? throw new InvalidOperationException($"No entity can be targeted by the '{capability}' operation.");
        return (operation, entity.Id);
    }
}
