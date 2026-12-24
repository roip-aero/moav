using System.Text.Json;
using Moav.Contracts.Serialization;

namespace Moav.Contracts.Catalog;

/// <summary>An independently identified origin of observations within the catalog.</summary>
/// <param name="ProviderId">Originating source providerId.</param>
/// <param name="DisplayName">Human-readable name. May change between revisions.</param>
/// <param name="Revision">Source catalog revision preserved with every descriptor and occurrence.</param>
/// <param name="Capabilities">Optional capabilities such as <c>entities</c>, <c>sourceTime</c> or <c>observationIdentity</c>.</param>
public sealed record SourceDescriptor(
    string ProviderId,
    string DisplayName,
    string Revision,
    IReadOnlyList<string> Capabilities)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string> Capabilities { get; init => field = Snapshot.List(value); } = Snapshot.List(Capabilities);
}

/// <summary>A named instance within a source, such as one fictional vehicle. The ID is local to its provider.</summary>
public sealed record EntityDescriptor(
    string ProviderId,
    string Id,
    string DisplayName,
    string? EntityType = null,
    string? Description = null);

/// <summary>Definition of a structured, coherent observation.</summary>
/// <param name="ProviderId">Owning source.</param>
/// <param name="Id">Namespaced report ID.</param>
/// <param name="DisplayName">Human-readable name.</param>
/// <param name="SchemaId">Immutable JSON Schema identity (see <see cref="SchemaDescriptor"/>).</param>
/// <param name="SchemaVersion">Integer schema version validated against each occurrence.</param>
/// <param name="EntityScoped">When true every occurrence must name an entity of the provider.</param>
/// <param name="ExpectedIntervalMs">Nominal production interval, if known.</param>
/// <param name="CategoryPath">Display category path. May change.</param>
/// <param name="Tags">Search tags. May change.</param>
/// <param name="Description">Optional description.</param>
public sealed record ReportDescriptor(
    string ProviderId,
    string Id,
    string DisplayName,
    string SchemaId,
    int SchemaVersion,
    bool EntityScoped,
    int? ExpectedIntervalMs,
    IReadOnlyList<string> CategoryPath,
    IReadOnlyList<string> Tags,
    string? Description = null)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string> CategoryPath { get; init => field = Snapshot.List(value); } = Snapshot.List(CategoryPath);

    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string> Tags { get; init => field = Snapshot.List(value); } = Snapshot.List(Tags);
}

/// <summary>Inclusive range outside which a valid value is flagged, never rejected.</summary>
public sealed record ExpectedRange(double? Minimum, double? Maximum);

/// <summary>
/// An explicitly addressable measurement owned by exactly one report. Values are extracted by JSON Pointer only;
/// undeclared fields are never extracted automatically.
/// </summary>
/// <param name="ProviderId">Owning source.</param>
/// <param name="Id">Namespaced signal ID. A new unit, type or meaning requires a new ID.</param>
/// <param name="ReportId">The single owning report.</param>
/// <param name="ValuePath">RFC 6901 JSON Pointer into the report data.</param>
/// <param name="ValueType">Logical value type.</param>
/// <param name="DisplayName">Human-readable name.</param>
/// <param name="Unit">Fictional unit, e.g. <c>count</c>. Null when dimensionless by definition.</param>
/// <param name="TimestampPath">Optional JSON Pointer to a per-signal source timestamp.</param>
/// <param name="EnumValues">Allowed symbols when <paramref name="ValueType"/> is <see cref="LogicalValueType.Enum"/>.</param>
/// <param name="ExpectedRange">Optional expected range used only for flagging.</param>
/// <param name="ExpectedIntervalMs">Nominal interval between measurements.</param>
/// <param name="StaleAfterMs">Freshness threshold measured on receipt time. Null means freshness is unknown once observed.</param>
/// <param name="CategoryPath">Display category path.</param>
/// <param name="Tags">Search tags.</param>
/// <param name="Description">Optional description.</param>
public sealed record SignalDescriptor(
    string ProviderId,
    string Id,
    string ReportId,
    string ValuePath,
    LogicalValueType ValueType,
    string DisplayName,
    string? Unit,
    string? TimestampPath,
    IReadOnlyList<string>? EnumValues,
    ExpectedRange? ExpectedRange,
    int? ExpectedIntervalMs,
    int? StaleAfterMs,
    IReadOnlyList<string> CategoryPath,
    IReadOnlyList<string> Tags,
    string? Description = null)
{
    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string>? EnumValues { get; init => field = Snapshot.OptionalList(value); } = Snapshot.OptionalList(EnumValues);

    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string> CategoryPath { get; init => field = Snapshot.List(value); } = Snapshot.List(CategoryPath);

    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<string> Tags { get; init => field = Snapshot.List(value); } = Snapshot.List(Tags);
}

/// <summary>An immutable JSON Schema (Draft 2020-12 subset) referenced by report descriptors.</summary>
public sealed record SchemaDescriptor(string SchemaId, int Version, JsonElement Schema)
{
    /// <summary>Immutable snapshot.</summary>
    public JsonElement Schema { get; init => field = Snapshot.Json(value); } = Snapshot.Json(Schema);
}

/// <summary>
/// Revisioned, immutable catalog snapshot exposed by the gateway. A deployment changes catalog only on restart.
/// </summary>
/// <param name="ApiVersion">Gateway API version, e.g. <c>1.0</c>.</param>
/// <param name="Revision">Catalog revision stored with each observation.</param>
/// <param name="AdapterInstanceId">Configured adapter instance, distinct from originating providerIds.</param>
/// <param name="Sources">Originating sources.</param>
/// <param name="Entities">Entities across all sources.</param>
/// <param name="Reports">Report descriptors.</param>
/// <param name="Signals">Signal descriptors.</param>
/// <param name="Schemas">Schemas referenced by reports and operations. Omitted from the manifest view.</param>
/// <param name="Operations">Approved operations. Omitted when the adapter offers none.</param>
public sealed record CatalogManifest(
    string ApiVersion,
    string Revision,
    string AdapterInstanceId,
    IReadOnlyList<SourceDescriptor> Sources,
    IReadOnlyList<EntityDescriptor> Entities,
    IReadOnlyList<ReportDescriptor> Reports,
    IReadOnlyList<SignalDescriptor> Signals,
    IReadOnlyList<SchemaDescriptor>? Schemas,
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
    public IReadOnlyList<SchemaDescriptor>? Schemas { get; init => field = Snapshot.OptionalList(value); } = Snapshot.OptionalList(Schemas);

    /// <summary>Immutable snapshot.</summary>
    public IReadOnlyList<OperationDescriptor>? Operations { get; init => field = Snapshot.OptionalList(value); } = Snapshot.OptionalList(Operations);
}
