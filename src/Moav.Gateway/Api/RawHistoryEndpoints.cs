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
        const string description = "Raw UTC [from,to) by explicit stream. Previous observations count toward the global limit of 10000. If hasMore, repeat the query with nextCursor as cursor within 15 minutes of the first page. Restart the query after gateway restart or retention. Coverage always uses receipt time. 503 HISTORY_DISABLED or HISTORY_UNAVAILABLE.";
        history.MapPost("/signals/query", (HttpContext context, HistoryQuery<SignalKey> query, CancellationToken token) =>
            ReadAsync<SignalKey, StreamKey, SignalObservation>(context, query,
                k => new(k.ProviderId, k.EntityId, k.SignalId), Store(context).QuerySignalsAsync, token,
                raw => AggregateAsync(context, query, raw, token)))
            .Produces<HistoryResult<SignalKey, SignalObservation>>().ProducesProblem(400).ProducesProblem(409).ProducesProblem(410).ProducesProblem(415).ProducesProblem(429).ProducesProblem(503)
            .WithDescription(description + AggregateDescription);
        history.MapPost("/reports/query", (HttpContext context, HistoryQuery<ReportKey> query, CancellationToken token) =>
            ReadAsync<ReportKey, ReportStreamKey, ReportObservation>(context, query,
                k => new(k.ProviderId, k.EntityId, k.ReportId), Store(context).QueryReportsAsync, token))
            .Produces<HistoryResult<ReportKey, ReportObservation>>().ProducesProblem(400).ProducesProblem(409).ProducesProblem(410).ProducesProblem(415).ProducesProblem(429).ProducesProblem(503)
            .WithDescription(description);
    }

    private static async Task<IResult> ReadAsync<TKey, TStream, T>(HttpContext context, HistoryQuery<TKey> request,
        Func<TKey, TStream> key, Func<RawQuery<TStream>, CancellationToken, Task<RawPage<TStream, T>>> read,
        CancellationToken token, Func<RawQuery<TStream>, Task<IResult>>? aggregate = null) where TStream : notnull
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
            QualityPolicy: request.QualityPolicy, IncludePrevious: request.IncludePrevious, Limit: request.Limit,
            Required: request.RequiredFlags, Excluded: request.ExcludedFlags);
        try
        {
            query.Validate();
        }
        catch (ArgumentException)
        {
            return ApiProblems.Validation(context, "Specify distinct valid stream keys, compatible flag filters and a limit from 1 to 10000.");
        }

        if (request.Mode != QueryMode.Raw && aggregate is null)
        {
            return Field(context, "mode", "Reports support only raw mode.");
        }
        if (request.Mode == QueryMode.NumericBuckets ? request.BucketWidthMs is null or <= 0 : request.BucketWidthMs != null)
        {
            return Field(context, "bucketWidthMs", "Specify a positive millisecond width only for numericBuckets.");
        }
        if (request.Mode != QueryMode.Raw)
        {
            return request.Cursor is null ? await aggregate!(query).ConfigureAwait(false)
                : Field(context, "cursor", "Only raw queries accept cursors.");
        }
        var time = context.RequestServices.GetRequiredService<TimeProvider>();
        var now = time.GetUtcNow();
        HistoryCursor? cursor = null;
        if (request.Cursor != null)
        {
            cursor = HistoryCursor.Decode(request.Cursor);
            if (cursor == null || cursor.Selection != HistoryCursor.Fingerprint(query))
            {
                return ApiProblems.Validation(context, "Use the unchanged cursor and original query.", HistoryErrors.InvalidCursor);
            }
            if (cursor.Expires <= now)
            {
                return ApiProblems.Create(context, 410, HistoryErrors.ExpiredCursor, "Cursor expired.", "Start a new query.");
            }
        }

        var store = Store(context);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var generation = await store.GetRetentionGenerationAsync(token).ConfigureAwait(false);
            var metadata = cursor?.Metadata ?? await MetadataAsync(context, new(from, to), token).ConfigureAwait(false);
            var position = metadata.CommittedPosition;
            if (cursor != null && (await store.GetPositionAsync(token).ConfigureAwait(false)).Lineage != cursor.Boundary.Lineage)
            {
                return ApiProblems.Create(context, 409, HistoryErrors.ForeignCursor, "Storage lineage changed.", "Start a new query.");
            }
            if (cursor != null && cursor.Generation != generation)
            {
                return RetentionProblem(context);
            }
            var boundary = cursor?.Boundary ?? new StoragePosition(position.Lineage, position.Token);
            var page = await read(query with { Boundary = boundary, After = cursor?.After }, token).ConfigureAwait(false);
            if (generation != await store.GetRetentionGenerationAsync(token).ConfigureAwait(false))
            {
                if (cursor != null)
                {
                    return RetentionProblem(context);
                }
                continue;
            }
            if (page.Status != PositionStatus.Available)
            {
                return ApiProblems.Create(context, 503, HistoryErrors.Unavailable, "History boundary unavailable.", "Retry with a new query.");
            }
            var next = page.Next == null ? null : new HistoryCursor(cursor?.Selection ?? HistoryCursor.Fingerprint(query),
                boundary, generation, page.Next, cursor?.Expires ?? now.AddMinutes(15), metadata).Encode();
            static RawItem<T> Item(HistoryItem<T> item) => new(item.Observation, Position(item.Position), item.Timestamp, item.UsedReceiptFallback);
            return Results.Ok(new HistoryResult<TKey, T>(
                [.. page.Series.Select((s, index) => new RawSeries<TKey, T>(request.Streams[index],
                    [.. s.Items.Select(Item)], s.Previous is null ? null : Item(s.Previous)))],
                metadata, page.Truncated, page.MissingSourceCount, next));
        }
        return ApiProblems.Create(context, 503, HistoryErrors.Unavailable, "History changed during retention.", "Retry with a new query.");
    }

    private static IResult RetentionProblem(HttpContext context) =>
        ApiProblems.Create(context, 410, HistoryErrors.CursorRetention, "Retention invalidated the cursor.", "Start a new query.");
}
