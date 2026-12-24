namespace Moav.Gateway.Api;

/// <summary>Maps the versioned REST API under <c>/api/v1</c>.</summary>
internal static class GatewayApi
{
    public const string Prefix = "/api/v1";

    public static IEndpointRouteBuilder MapGatewayApi(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup(Prefix);
        SystemEndpoints.Map(api);
        CatalogEndpoints.Map(api);
        CurrentSignalsEndpoints.Map(api);
        CurrentReportsEndpoints.Map(api);
        SchemaEndpoints.Map(api);
        HistoryEndpoints.Map(api);
        RequestEndpoints.Map(api);
        return endpoints;
    }
}
