using Moav.Application.History.Models;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Identity;
using Moav.Contracts.Observations;

namespace Moav.Gateway.Api;

internal static partial class HistoryEndpoints
{
    private static void MapRaw(RouteGroupBuilder history)
    {
        const string description = "Raw UTC [from,to) by explicit stream. Previous observations count toward the global limit of 10000. If hasMore, narrow the query. No cursor is issued. Coverage always uses receipt time. 503 HISTORY_DISABLED or HISTORY_UNAVAILABLE.";
        history.MapPost("/signals/query", (HttpContext context, HistoryQuery<SignalKey> query, CancellationToken token) =>
            ReadAsync<SignalKey, StreamKey, SignalObservation>(context, query,
                k => new(k.ProviderId, k.EntityId, k.SignalId), Store(context).QuerySignalsAsync, token))
            .Produces<HistoryResult<SignalKey, SignalObservation>>().ProducesProblem(400).ProducesProblem(415).ProducesProblem(503)
            .WithDescription(description);
        history.MapPost("/reports/query", (HttpContext context, HistoryQuery<ReportKey> query, CancellationToken token) =>
            ReadAsync<ReportKey, ReportStreamKey, ReportObservation>(context, query,
                k => new(k.ProviderId, k.EntityId, k.ReportId), Store(context).QueryReportsAsync, token))
            .Produces<HistoryResult<ReportKey, ReportObservation>>().ProducesProblem(400).ProducesProblem(415).ProducesProblem(503)
            .WithDescription(description);
    }

    private static async Task<IResult> ReadAsync<TKey, TStream, T>(HttpContext context, HistoryQuery<TKey> request,
        Func<TKey, TStream> key, Func<RawQuery<TStream>, CancellationToken, Task<RawPage<TStream, T>>> read,
        CancellationToken token) where TStream : notnull
    {
        if (!Utc(request.From, out var from) || !Utc(request.To, out var to) || from >= to)
        {
            return InvalidInterval(context);
        }
        if (request.Streams is not { Count: > 0 and <= 10000 } || request.Streams.Any(k => k is null))
        {
            return ApiProblems.Validation(context, "Specify between 1 and 10000 explicit streams.");
        }
        var clock = request.TimeBasis switch
        {
            TimeBasis.Source => HistoryClock.Source,
            TimeBasis.Received => HistoryClock.Received,
            TimeBasis.Effective => HistoryClock.Effective,
            _ => throw new InvalidOperationException()
        };
        var query = new RawQuery<TStream>([.. request.Streams.Select(key)], from, to, clock,
            QualityPolicy: request.QualityPolicy, IncludePrevious: request.IncludePrevious, Limit: request.Limit);
        try
        {
            query.Validate();
        }
        catch (ArgumentException)
        {
            return ApiProblems.Validation(context, "Specify distinct valid stream keys and a limit from 1 to 10000.");
        }

        var store = Store(context);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var generation = await store.GetRetentionGenerationAsync(token).ConfigureAwait(false);
            var metadata = await MetadataAsync(context, new(from, to), token).ConfigureAwait(false);
            var position = metadata.CommittedPosition;
            var page = await read(query with { Boundary = new(position.Lineage, position.Token) }, token).ConfigureAwait(false);
            if (generation != await store.GetRetentionGenerationAsync(token).ConfigureAwait(false))
            {
                continue;
            }
            if (page.Status != PositionStatus.Available)
            {
                return ApiProblems.Create(context, 503, HistoryErrors.Unavailable, "History boundary unavailable.", "Retry with a new query.");
            }
            static RawItem<T> Item(HistoryItem<T> item) => new(item.Observation, Position(item.Position), item.Timestamp, item.UsedReceiptFallback);
            return Results.Ok(new HistoryResult<TKey, T>(
                [.. page.Series.Select((s, index) => new RawSeries<TKey, T>(request.Streams[index],
                    [.. s.Items.Select(Item)], s.Previous is null ? null : Item(s.Previous)))],
                metadata, page.Truncated, page.MissingSourceCount));
        }
        return ApiProblems.Create(context, 503, HistoryErrors.Unavailable, "History changed during retention.", "Retry with a new query.");
    }
}
