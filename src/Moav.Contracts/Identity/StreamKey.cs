using System.Text.Json.Serialization;

namespace Moav.Contracts.Identity;

/// <summary>
/// Identity of a stream within one deployment: (providerId, optional entityId, signalId or reportId).
/// Comparison is ordinal and case-sensitive. A local entity ID is meaningful only together with its providerId.
/// </summary>
/// <param name="ProviderId">Originating source providerId, e.g. <c>example.source</c>.</param>
/// <param name="EntityId">Entity scoped to the provider, or null for source-level streams.</param>
/// <param name="Id">Signal ID for signal streams or report ID for report streams.</param>
public sealed record StreamKey(string ProviderId, string? EntityId, string Id)
{
    /// <summary>Creates a stream key after validating every component.</summary>
    public static StreamKey Create(string providerId, string? entityId, string id)
    {
        ResourceId.EnsureNamespaced(providerId, nameof(providerId));
        if (entityId is not null)
        {
            ResourceId.EnsureLocal(entityId, nameof(entityId));
        }

        ResourceId.EnsureNamespaced(id, nameof(id));
        return new StreamKey(providerId, entityId, id);
    }

    /// <summary>True when all components are valid identifiers. Not serialized.</summary>
    [JsonIgnore]
    public bool IsValid =>
        ResourceId.IsValidNamespaced(ProviderId) &&
        (EntityId is null || ResourceId.IsValidLocal(EntityId)) &&
        ResourceId.IsValidNamespaced(Id);

    /// <inheritdoc />
    public override string ToString() => EntityId is null ? $"{ProviderId}/{Id}" : $"{ProviderId}/{EntityId}/{Id}";
}
