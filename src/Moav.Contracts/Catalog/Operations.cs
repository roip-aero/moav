using Moav.Contracts.Serialization;

namespace Moav.Contracts.Catalog;

/// <summary>Whether an operation addresses an entity.</summary>
public enum OperationTargetRequirement
{
    /// <summary>The operation addresses its source only; an entityId is rejected.</summary>
    None,

    /// <summary>An entityId may be supplied.</summary>
    Optional,

    /// <summary>An entityId is required.</summary>
    Required,
}

/// <summary>Target policy of an operation.</summary>
/// <param name="Requirement">Whether an entity is addressed.</param>
/// <param name="EntityTypes">Allowed <see cref="EntityDescriptor.EntityType"/> values. Empty allows every entity of the source.</param>
public sealed record OperationTargetPolicy(OperationTargetRequirement Requirement, IReadOnlyList<string> EntityTypes)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string> EntityTypes { get; init => field = Snapshot.List(value); } = Snapshot.List(EntityTypes);
}

/// <summary>Reference to an immutable <see cref="SchemaDescriptor"/> of the same catalog.</summary>
public sealed record OperationSchemaReference(string SchemaId, int Version);

/// <summary>Total deadline bounds, measured from acceptance.</summary>
/// <param name="MinimumMs">Shortest timeout a submission may request.</param>
/// <param name="DefaultMs">Timeout applied when a submission requests none.</param>
/// <param name="MaximumMs">Longest timeout a submission may request, at most <see cref="CeilingMs"/>.</param>
public sealed record OperationTimeout(int MinimumMs, int DefaultMs, int MaximumMs)
{
    /// <summary>Largest total deadline any operation may declare.</summary>
    public const int CeilingMs = 120_000;
}

/// <summary>Concurrency of an operation.</summary>
/// <param name="Limit">Executions allowed at once, from 1 to <see cref="MaximumLimit"/>.</param>
/// <param name="Group">Optional group shared by operations of one source. Members declare the same limit.</param>
public sealed record OperationConcurrency(int Limit = 1, string? Group = null)
{
    /// <summary>Largest limit an operation may declare (the default worker count).</summary>
    public const int MaximumLimit = 4;
}

/// <summary>
/// An approved application operation. Data only: it carries no UI definition, script, destination or message template.
/// </summary>
/// <param name="ProviderId">Owning source.</param>
/// <param name="Id">Stable namespaced operation ID.</param>
/// <param name="Version">Positive operation version a submission must name.</param>
/// <param name="Description">What the operation does.</param>
/// <param name="Category">Semantic category.</param>
/// <param name="Capabilities">Semantic capabilities.</param>
/// <param name="InputSchema">Schema of the submitted input.</param>
/// <param name="OutputSchema">Schema of a successful result. A null result is valid only when this schema declares null.</param>
/// <param name="Target">Target policy and allowed entity types.</param>
/// <param name="Timeout">Deadline bounds.</param>
/// <param name="SupportsProgress">The operation may report progress.</param>
/// <param name="Cancellable">A running execution accepts cooperative cancellation.</param>
/// <param name="Concurrency">Null means one execution at a time and no shared group.</param>
public sealed record OperationDescriptor(
    string ProviderId,
    string Id,
    int Version,
    string Description,
    string Category,
    IReadOnlyList<string> Capabilities,
    OperationSchemaReference InputSchema,
    OperationSchemaReference OutputSchema,
    OperationTargetPolicy Target,
    OperationTimeout Timeout,
    bool SupportsProgress,
    bool Cancellable,
    OperationConcurrency? Concurrency = null)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string> Capabilities { get; init => field = Snapshot.List(value); } = Snapshot.List(Capabilities);
}
