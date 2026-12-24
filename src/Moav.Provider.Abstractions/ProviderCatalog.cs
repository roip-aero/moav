using Moav.Contracts.Catalog;
using Moav.Contracts.Serialization;

namespace Moav.Provider.Abstractions;

/// <summary>
/// A consistent revision of descriptors supplied by a provider. The gateway validates it, prepares schemas and extraction
/// paths, and publishes it as part of an immutable <see cref="CatalogManifest"/>.
/// </summary>
/// <param name="Revision">Provider catalog revision.</param>
/// <param name="Sources">Originating sources. A standalone provider supplies exactly its own source.</param>
/// <param name="Entities">Supported entities.</param>
/// <param name="Reports">Report descriptors.</param>
/// <param name="Signals">Signal descriptors.</param>
/// <param name="Schemas">Schemas referenced by the reports and operations.</param>
/// <param name="Operations">Approved operations. Null for a read-only provider. A provider that declares operations also implements <see cref="IOperationExecutor"/>.</param>
public sealed record ProviderCatalog(
    string Revision,
    IReadOnlyList<SourceDescriptor> Sources,
    IReadOnlyList<EntityDescriptor> Entities,
    IReadOnlyList<ReportDescriptor> Reports,
    IReadOnlyList<SignalDescriptor> Signals,
    IReadOnlyList<SchemaDescriptor> Schemas,
    IReadOnlyList<OperationDescriptor>? Operations = null)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<SourceDescriptor> Sources { get; init => field = Snapshot.List(value); } = Snapshot.List(Sources);

    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<EntityDescriptor> Entities { get; init => field = Snapshot.List(value); } = Snapshot.List(Entities);

    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<ReportDescriptor> Reports { get; init => field = Snapshot.List(value); } = Snapshot.List(Reports);

    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<SignalDescriptor> Signals { get; init => field = Snapshot.List(value); } = Snapshot.List(Signals);

    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<SchemaDescriptor> Schemas { get; init => field = Snapshot.List(value); } = Snapshot.List(Schemas);

    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<OperationDescriptor>? Operations { get; init => field = Snapshot.OptionalList(value); } = Snapshot.OptionalList(Operations);
}
