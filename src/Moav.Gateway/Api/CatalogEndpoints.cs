using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using Moav.Contracts.Catalog;
using Moav.Contracts.Errors;
using Moav.Contracts.Observations;
using Moav.Contracts.Serialization;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Api;

/// <summary>Catalog manifest and paged, source-filtered descriptor collections.</summary>
internal static class CatalogEndpoints
{
    private const string ManifestView = "manifest";
    private const string FullView = "full";

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/catalog", GetCatalog)
            .AddOpenApiOperationTransformer((operation, _, _) =>
            {
                var view = operation.Parameters!.OfType<OpenApiParameter>().Single(p => p.Name == "view");
                view.Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Enum = [JsonValue.Create(ManifestView), JsonValue.Create(FullView)],
                };
                operation.Parameters!.Add(new OpenApiParameter
                {
                    Name = HeaderNames.IfNoneMatch,
                    In = ParameterLocation.Header,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                });
                foreach (var (status, result) in operation.Responses!)
                {
                    if (status is not ("200" or "304") || result is not OpenApiResponse response)
                    {
                        continue;
                    }

                    response.Headers = new Dictionary<string, IOpenApiHeader>
                    {
                        [HeaderNames.ETag] = new OpenApiHeader { Schema = new OpenApiSchema { Type = JsonSchemaType.String } },
                    };
                }

                return Task.CompletedTask;
            })
            .Produces<CatalogManifest>().ProducesProblem(400).ProducesProblem(503).Produces(304);
        api.MapGet("/reports", (HttpContext context, GatewayRuntime runtime, string? providerId, string? search, int? limit, string? cursor) =>
            List(context, runtime, catalog => catalog.Reports, d => d.ProviderId,
                d => [d.Id, d.DisplayName, d.Description, .. d.CategoryPath, .. d.Tags], providerId, search, limit, cursor))
            .Produces<Page<ReportDescriptor>>().ProducesProblem(400).ProducesProblem(503);
        api.MapGet("/signals", (HttpContext context, GatewayRuntime runtime, string? providerId, string? search, int? limit, string? cursor) =>
            List(context, runtime, catalog => catalog.Signals, d => d.ProviderId,
                d => [d.Id, d.DisplayName, d.Description, .. d.CategoryPath, .. d.Tags], providerId, search, limit, cursor))
            .Produces<Page<SignalDescriptor>>().ProducesProblem(400).ProducesProblem(503);
        api.MapGet("/entities", (HttpContext context, GatewayRuntime runtime, string? providerId, string? search, int? limit, string? cursor) =>
            List(context, runtime, catalog => catalog.Entities, d => d.ProviderId,
                d => [d.Id, d.DisplayName, d.Description, d.EntityType], providerId, search, limit, cursor))
            .Produces<Page<EntityDescriptor>>().ProducesProblem(400).ProducesProblem(503);
        api.MapGet("/reports/{id}", (HttpContext context, GatewayRuntime runtime, string id, string? providerId) =>
            Get(context, runtime, "Report", catalog => catalog.Reports, report => report.ProviderId, report => report.Id, id, providerId))
            .Produces<ReportDescriptor>().ProducesProblem(400).ProducesProblem(503).ProducesProblem(404);
        api.MapGet("/signals/{id}", (HttpContext context, GatewayRuntime runtime, string id, string? providerId) =>
            Get(context, runtime, "Signal", catalog => catalog.Signals, signal => signal.ProviderId, signal => signal.Id, id, providerId))
            .Produces<SignalDescriptor>().ProducesProblem(400).ProducesProblem(503).ProducesProblem(404);
        api.MapGet("/entities/{id}", GetEntity)
            .AddOpenApiOperationTransformer((operation, _, _) =>
            {
                var provider = operation.Parameters!.OfType<OpenApiParameter>().Single(p => p.Name == "providerId");
                provider.Required = true;
                return Task.CompletedTask;
            })
            .Produces<EntityDescriptor>().ProducesProblem(400).ProducesProblem(503).ProducesProblem(404);
        api.MapGet("/operations", (HttpContext context, GatewayRuntime runtime, string? providerId, string? search, int? limit, string? cursor) =>
            List(context, runtime, catalog => catalog.Operations ?? [], d => d.ProviderId,
                d => [d.Id, d.Description, d.Category, .. d.Capabilities], providerId, search, limit, cursor))
            .Produces<Page<OperationDescriptor>>().ProducesProblem(400).ProducesProblem(503);
        api.MapGet("/operations/{id}", (HttpContext context, GatewayRuntime runtime, string id, string? providerId) =>
            Get(context, runtime, "Operation", catalog => catalog.Operations ?? [], operation => operation.ProviderId,
                operation => operation.Id, id, providerId))
            .Produces<OperationDescriptor>().ProducesProblem(400).ProducesProblem(503).ProducesProblem(404);
    }

    private static IResult GetCatalog(HttpContext context, GatewayRuntime runtime, string? view)
    {
        if (runtime.Data is not { } data)
        {
            return ApiProblems.ProviderUnavailable(context);
        }

        var full = view switch
        {
            null or ManifestView => false,
            FullView => true,
            _ => (bool?)null,
        };
        if (full is null)
        {
            return ApiProblems.Validation(context, $"view must be '{ManifestView}' or '{FullView}'.");
        }

        // The manifest omits schemas; the full view includes them. Each view has its own validator.
        var manifest = full.Value ? data.Catalog.Manifest : data.Catalog.Manifest with { Schemas = null };
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest, MoavJson.Options);
        var etag = new EntityTagHeaderValue($"\"{Convert.ToHexString(SHA256.HashData(json))}\"");
        var headers = context.Response.GetTypedHeaders();
        headers.ETag = etag;
        headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        var ifNoneMatch = context.Request.GetTypedHeaders().IfNoneMatch;
        if (ifNoneMatch.Any(tag => tag.Equals(EntityTagHeaderValue.Any) || tag.Compare(etag, useStrongComparison: false)))
        {
            return TypedResults.StatusCode(StatusCodes.Status304NotModified);
        }

        return TypedResults.Bytes(json, "application/json; charset=utf-8");
    }

    private static IResult GetEntity(HttpContext context, GatewayRuntime runtime, string id, string? providerId)
    {
        if (runtime.Data is null)
        {
            return ApiProblems.ProviderUnavailable(context);
        }

        // Entity IDs are local to their provider, so the provider is always required.
        if (string.IsNullOrEmpty(providerId))
        {
            return ApiProblems.Validation(context, "providerId is required for local entity IDs.", ErrorCodes.AmbiguousTarget);
        }

        return Get(context, runtime, "Entity", catalog => catalog.Entities, entity => entity.ProviderId, entity => entity.Id, id, providerId);
    }

    private static IResult List<T>(
        HttpContext context,
        GatewayRuntime runtime,
        Func<CatalogManifest, IReadOnlyList<T>> select,
        Func<T, string> provider,
        Func<T, IEnumerable<string?>> searchableFields,
        string? providerId,
        string? search,
        int? limit,
        string? cursor)
    {
        if (runtime.Data is not { } data)
        {
            return ApiProblems.ProviderUnavailable(context);
        }

        var all = select(data.Catalog.Manifest);
        var term = search?.Trim();
        IReadOnlyList<T> items = providerId is null && string.IsNullOrEmpty(term) ? all : [.. all.Where(item =>
            (providerId is null || string.Equals(provider(item), providerId, StringComparison.Ordinal)) &&
            (string.IsNullOrEmpty(term) || searchableFields(item).Any(field => field?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)))];
        var (page, error) = PageCursor.Build(items, data.Catalog.Revision, limit, cursor);
        return page is null ? ApiProblems.Validation(context, error!) : TypedResults.Ok(page);
    }

    private static IResult Get<T>(
        HttpContext context,
        GatewayRuntime runtime,
        string kind,
        Func<CatalogManifest, IReadOnlyList<T>> select,
        Func<T, string> provider,
        Func<T, string> identity,
        string id,
        string? providerId)
    {
        if (runtime.Data is not { } data)
        {
            return ApiProblems.ProviderUnavailable(context);
        }

        var matches = select(data.Catalog.Manifest)
            .Where(item => string.Equals(identity(item), id, StringComparison.Ordinal) &&
                (providerId is null || string.Equals(provider(item), providerId, StringComparison.Ordinal)))
            .Take(2)
            .ToList();
        return matches.Count switch
        {
            0 => ApiProblems.NotFound(context, providerId is null
                ? $"{kind} '{id}' is not in the catalog."
                : $"{kind} '{id}' of '{providerId}' is not in the catalog."),
            1 => TypedResults.Ok(matches[0]),
            _ => ApiProblems.Validation(context, $"{kind} '{id}' is declared by more than one source; specify providerId.", ErrorCodes.AmbiguousTarget),
        };
    }
}
