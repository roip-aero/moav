using Moav.Contracts.Catalog;
using Moav.Contracts.Errors;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Api;

/// <summary><c>GET /schemas/{schemaId}/versions/{version}</c>: one immutable schema of the active catalog.</summary>
internal static class SchemaEndpoints
{
    public static void Map(RouteGroupBuilder api) => api.MapGet("/schemas/{schemaId}/versions/{version}", Get)
        .Produces<SchemaDescriptor>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503)
        .WithDescription("Optional revision scopes the lookup to a catalog revision. Only the active revision is served. " +
            "Any other returns 409 CATALOG_REVISION_UNAVAILABLE.");

    private static IResult Get(HttpContext context, GatewayRuntime runtime, string schemaId, int version, string? revision)
    {
        if (runtime.Data is not { } data)
        {
            return ApiProblems.ProviderUnavailable(context);
        }

        if (version <= 0)
        {
            return ApiProblems.Validation(context, "version must be a positive integer.");
        }

        if (revision is not null && !string.Equals(revision, data.Catalog.Revision, StringComparison.Ordinal))
        {
            return ApiProblems.Create(context, StatusCodes.Status409Conflict, ErrorCodes.CatalogRevisionUnavailable,
                "The catalog revision is not available.",
                $"The active catalog revision is '{data.Catalog.Revision}'. Refresh the catalog.");
        }

        var schema = data.Catalog.Manifest.Schemas?.FirstOrDefault(candidate =>
            candidate.Version == version && string.Equals(candidate.SchemaId, schemaId, StringComparison.Ordinal));
        return schema is null
            ? ApiProblems.NotFound(context, $"Schema '{schemaId}' version {version} is not in the catalog.")
            : TypedResults.Ok(schema);
    }
}
