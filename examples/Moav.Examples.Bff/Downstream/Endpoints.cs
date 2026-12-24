using Microsoft.Extensions.Options;
using Moav.Client;
using Moav.Contracts.Identity;
using Moav.Examples.Bff.Hosting;
using Moav.Examples.Bff.Records;

namespace Moav.Examples.Bff.Downstream;

/// <summary>The application's downstream HTTP surface.</summary>
internal static class Endpoints
{
    public static void MapDownstream(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/status", (IEnumerable<GatewayLink> links) => links.Select(link => link.Status()).ToArray());

        // Local reads: served from the application's database whether or not a gateway is reachable.
        api.MapGet("/collection", (IEnumerable<GatewayLink> links, CollectionState state) => links.Select(link => state.Read(link.Name)).ToArray());
        api.MapGet("/records", (string gateway, string? stream, int? limit, RecordStore store) =>
            store.Records(gateway, stream, Math.Clamp(limit ?? 100, 1, 1000)));

        api.MapGet("/gateways/{gateway}/streams", StreamsAsync);
        api.MapGet("/gateways/{gateway}/current", CurrentAsync);
        api.MapGet("/gateways/{gateway}/live", LiveAsync);
    }

    /// <summary>Everything the gateway's catalog offers. No identifier is known to the application in advance.</summary>
    private static async Task<IResult> StreamsAsync(string gateway, IEnumerable<GatewayLink> links, CancellationToken cancellationToken)
    {
        if (Find(links, gateway) is not { } link)
        {
            return Results.NotFound();
        }

        try
        {
            var catalog = await link.Client.GetCatalogAsync(cancellationToken: cancellationToken);
            var reports = catalog.Reports.ToDictionary(report => (report.ProviderId, report.Id));
            var sources = catalog.Sources.ToDictionary(source => source.ProviderId, source => source.DisplayName);
            var entities = catalog.Entities.ToLookup(entity => entity.ProviderId);
            var streams =
                from signal in catalog.Signals
                from entity in reports[(signal.ProviderId, signal.ReportId)].EntityScoped ? entities[signal.ProviderId] : [null!]
                select new StreamDto(
                    StreamIds.Encode(new(signal.ProviderId, entity?.Id, signal.Id)),
                    sources.GetValueOrDefault(signal.ProviderId, signal.ProviderId),
                    entity?.Id,
                    entity?.DisplayName,
                    signal.DisplayName,
                    signal.Unit,
                    signal.ValueType.ToString().ToLowerInvariant());
            return Results.Ok(streams.ToArray());
        }
        catch (MoavException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> CurrentAsync(
        string gateway, string[] stream, IEnumerable<GatewayLink> links, IOptions<BffOptions> options, CancellationToken cancellationToken)
    {
        if (Find(links, gateway) is not { } link)
        {
            return Results.NotFound();
        }

        if (Keys(stream, options.Value) is not { } keys)
        {
            return InvalidSelection();
        }

        try
        {
            var catalog = await link.Client.GetCatalogAsync(cancellationToken: cancellationToken);
            var descriptors = catalog.Signals.ToDictionary(signal => (signal.ProviderId, signal.Id));
            var current = await link.Client.QueryCurrentSignalsAsync(keys, cancellationToken);
            return Results.Ok(new ReadingsDto([.. current.Items.Where(state => state.Latest is not null).Select(state =>
                Transformation.ToReading(state.Latest!, descriptors.GetValueOrDefault((state.ProviderId, state.SignalId)), state.Freshness))]));
        }
        catch (MoavApiException error) when ((int)error.Status is >= 400 and < 500)
        {
            return InvalidSelection();
        }
        catch (MoavException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> LiveAsync(
        string gateway,
        string[] stream,
        IEnumerable<GatewayLink> links,
        IOptions<BffOptions> options,
        IHostApplicationLifetime lifetime,
        HttpContext context)
    {
        if (Find(links, gateway) is not { } link)
        {
            return Results.NotFound();
        }

        if (Keys(stream, options.Value) is not { } keys)
        {
            return InvalidSelection();
        }

        if (!link.IsConnected)
        {
            return Unavailable();
        }

        var session = new LiveSession(link, keys, TimeSpan.FromMilliseconds(options.Value.RetryDelayMs));
        try
        {
            // Acquired before the response starts, so a refused selection is still a status code.
            var lease = await session.AcquireAsync(context.RequestAborted);
            context.Response.RegisterForDisposeAsync(lease);
            return TypedResults.ServerSentEvents(session.RunAsync(lease, lifetime.ApplicationStopping));
        }
        catch (MoavSubscriptionException error) when (error.Rejections.Count > 0)
        {
            return InvalidSelection();
        }
        catch (Exception error) when (error is MoavException or InvalidOperationException)
        {
            return Unavailable();
        }
    }

    private static GatewayLink? Find(IEnumerable<GatewayLink> links, string name) =>
        links.FirstOrDefault(link => string.Equals(link.Name, name, StringComparison.Ordinal));

    private static StreamKey[]? Keys(string[] ids, BffOptions options)
    {
        if (ids.Length == 0 || ids.Length > options.MaxStreamsPerConsumer)
        {
            return null;
        }

        var keys = new StreamKey[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            if (!StreamIds.TryDecode(ids[i], out var key))
            {
                return null;
            }

            keys[i] = key;
        }

        return [.. keys.Distinct()];
    }

    private static IResult InvalidSelection() => Results.Problem("Select streams listed by this application.", statusCode: 400);

    private static IResult Unavailable() => Results.Problem("The upstream is not available.", statusCode: 503);
}
