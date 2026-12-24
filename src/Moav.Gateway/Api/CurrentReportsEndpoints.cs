using Microsoft.Extensions.Options;
using Moav.Application;
using Moav.Contracts.Errors;
using Moav.Contracts.Observations;
using Moav.Contracts.Subscriptions;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Api;

/// <summary><c>POST /current/reports/query</c>: current state of an explicit list of report streams.</summary>
internal static class CurrentReportsEndpoints
{
    public static void Map(RouteGroupBuilder api) => api.MapPost("/current/reports/query", Query)
        .Produces<CurrentReportsResult>().ProducesProblem(400).ProducesProblem(415).ProducesProblem(503);

    private static IResult Query(HttpContext context, GatewayRuntime runtime, IOptions<IngestionOptions> ingestionOptions, CurrentReportsQuery query)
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

        var limit = ingestionOptions.Value.MaxReportStreamsPerSubscription;
        if (streams.Count > limit)
        {
            return ApiProblems.Validation(context, $"A query may name at most {limit} streams.", ErrorCodes.LimitExceeded);
        }

        // Validate every stream so the caller learns every problem at once.
        var rejections = new List<ReportStreamRejection>();
        foreach (var stream in streams)
        {
            if (data.Live.CheckReportStream(stream) is { } problem)
            {
                rejections.Add(new ReportStreamRejection(stream, problem.Code, problem.Detail));
            }
        }

        if (rejections.Count > 0)
        {
            var code = rejections.TrueForAll(r => r.Code == rejections[0].Code) ? rejections[0].Code : ErrorCodes.ValidationFailed;
            return ApiProblems.Validation(context, $"{rejections.Count} of {streams.Count} streams are invalid.", code, rejections);
        }

        return TypedResults.Ok(new CurrentReportsResult(runtime.GatewaySessionId, data.Catalog.Revision, data.Live.QueryReports(streams)));
    }
}
