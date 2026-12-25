using Microsoft.Data.Sqlite;
using Moav.Examples.Bff.Records;

namespace Moav.Examples.Bff.Hosting;

/// <summary>Whether the connection to one gateway works now.</summary>
public enum UpstreamConnection
{
    Connected,

    /// <summary>It worked before and is being re-established.</summary>
    Reconnecting,

    /// <summary>Never connected, given up until the next attempt, or incompatible.</summary>
    Unavailable,
}

/// <summary>
/// The host probes. Liveness is the process alone. Readiness is this application's own health, which is its database; the
/// upstreams are reported beside it and never decide it, because local data stays readable without a gateway.
/// </summary>
internal static class Health
{
    public const string PathPrefix = "/health";

    public static void MapHealth(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health/live", () => Results.Ok());
        app.MapGet("/health/ready", (HttpContext context, RecordStore store, IEnumerable<GatewayLink> links) =>
        {
            var database = "Healthy";
            try
            {
                store.Probe();
            }
            catch (SqliteException)
            {
                database = "Unhealthy";
            }

            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(
                new HealthDto(
                    database,
                    new Dictionary<string, HealthEntryDto> { ["database"] = new(database) },
                    [.. links.Select(link => new UpstreamHealthDto(link.Name, link.Connection()))]),
                statusCode: database == "Healthy" ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        });
    }

    private sealed record HealthDto(string Status, IReadOnlyDictionary<string, HealthEntryDto> Entries, IReadOnlyList<UpstreamHealthDto> Upstream);

    private sealed record HealthEntryDto(string Status);

    private sealed record UpstreamHealthDto(string Gateway, UpstreamConnection State);
}
