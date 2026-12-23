using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Contracts.Errors;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Api;

/// <summary><c>POST /current/signals/query</c>: current state of an explicit list of signal streams.</summary>
internal static class CurrentSignalsEndpoints
{
    public static void Map(RouteGroupBuilder api) => api.MapPost("/current/signals/query", Query)
        .Produces<CurrentSignalsResult>().ProducesProblem(400).ProducesProblem(415).ProducesProblem(503);

    private static IResult Query(HttpContext context, GatewayRuntime runtime, IOptions<IngestionOptions> ingestionOptions, CurrentSignalsQuery query)
    {
        if (runtime.Data is not { } data)
        {
            return ApiProblems.ProviderUnavailable(context);
        }

        var streams = query.Streams;
        if (streams.Count == 0 || streams.Any(stream => stream is null))
        {
            return ApiProblems.Validation(context, "streams must list at least one stream key and no nulls.");
        }

        var limit = ingestionOptions.Value.MaxSignalStreamsPerSubscription;
        if (streams.Count > limit)
        {
            return ApiProblems.Validation(context, $"A query may name at most {limit} streams.", ErrorCodes.LimitExceeded);
        }

        // Validate every stream so the caller learns every problem at once.
        var rejections = new List<StreamRejection>();
        foreach (var stream in streams)
        {
            if (data.Catalog.CheckSignalStream(stream) is { } problem)
            {
                rejections.Add(new StreamRejection(stream, problem.Code, problem.Detail));
            }
        }

        if (rejections.Count > 0)
        {
            var code = rejections.TrueForAll(r => r.Code == rejections[0].Code) ? rejections[0].Code : ErrorCodes.ValidationFailed;
            return ApiProblems.Validation(context, $"{rejections.Count} of {streams.Count} streams are invalid.", code, rejections);
        }

        return TypedResults.Ok(new CurrentSignalsResult(runtime.GatewaySessionId, data.Catalog.Revision, data.Live.Query(streams)));
    }
}
