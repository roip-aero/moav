using System.Globalization;
using Microsoft.Extensions.Options;
using Moav.Application.History.Contracts;
using Moav.Application.History.Models;
using Moav.Contracts.Errors;
using Moav.Contracts.History;
using Moav.Contracts.Serialization;
using Moav.Gateway.Composition;
using Moav.Gateway.Diagnostics;
using Moav.Gateway.Runtime;

namespace Moav.Gateway.Api;

internal static partial class HistoryEndpoints
{
    /// <summary>Historical queries served at once.</summary>
    public const int MaximumQueries = 16;

    public static void Map(RouteGroupBuilder api)
    {
        var history = api.MapGroup("/history");
        var permits = new SemaphoreSlim(MaximumQueries, MaximumQueries);
        history.AddEndpointFilter((context, next) => StorageAsync(context, next, permits));
        MapRaw(history);
        MapExport(history);
        history.MapGet("/reports/{observationRef}", ParentAsync)
            .Produces<HistoryParent>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(410).ProducesProblem(429).ProducesProblem(503)
            .WithDescription("Original report, children and schema. 409 PARENT_PENDING, 410 PARENT_EXPIRED, 404 PARENT_UNKNOWN. 503 HISTORY_DISABLED or HISTORY_UNAVAILABLE.");
        history.MapPost("/recovery/query", RecoverAsync)
            .Produces<RecoveryResult>().ProducesProblem(400).ProducesProblem(409).ProducesProblem(410).ProducesProblem(415).ProducesProblem(429).ProducesProblem(503)
            .WithDescription("Read complete occurrences in (after,through]. Omit through on the first request, then reuse it with the last processed position. 409 CHECKPOINT_FOREIGN or 410 CHECKPOINT_EXPIRED requires a new snapshot. 503 HISTORY_DISABLED or HISTORY_UNAVAILABLE.");
        history.MapGet("/availability", AvailabilityAsync)
            .Produces<HistoryAvailability>().ProducesProblem(400).ProducesProblem(429).ProducesProblem(503)
            .WithDescription("Recorder-wide receipt coverage over UTC [from,to), defaulting to the configured retention window. 503 HISTORY_DISABLED or HISTORY_UNAVAILABLE.");
    }

    private static async ValueTask<object?> StorageAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next, SemaphoreSlim permits)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        if (!context.RequestServices.GetRequiredService<IOptions<HistoryOptions>>().Value.Enabled)
        {
            return ApiProblems.Create(context, 503, HistoryErrors.Disabled, "History is disabled.", "Recording is disabled for this gateway.");
        }
        try
        {
            if (context.RequestServices.GetRequiredService<HistoryRuntime>().Recorder is not null)
            {
                if (!await permits.WaitAsync(0, context.RequestAborted).ConfigureAwait(false))
                {
                    context.Response.Headers.RetryAfter = "1";
                    return ApiProblems.Create(context, 429, HistoryErrors.QueryLimit, "History query limit reached.",
                        "All 16 history readers are busy. Retry after one second or reduce concurrent requests.");
                }
                var time = context.RequestServices.GetRequiredService<TimeProvider>();
                var started = time.GetTimestamp();
                try
                {
                    return await next(invocation).ConfigureAwait(false);
                }
                finally
                {
                    permits.Release();
                    context.RequestServices.GetRequiredService<GatewayMetrics>()
                        .HistoryQueried(QueryKind(context), time.GetElapsedTime(started));
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !context.RequestAborted.IsCancellationRequested)
        {
            var failure = ex.GetType().Name;
            if (context.RequestServices.GetRequiredService<FailureLimiter>().Allow("history.read:" + failure))
            {
                LogReadFailure(context.RequestServices.GetRequiredService<ILogger<HistoryRuntime>>(), failure);
            }
            if (context.Response.HasStarted)
            {
                context.Abort();
                return Results.Empty;
            }
            context.Response.Headers.Remove("Content-Disposition");
        }
        return ApiProblems.Create(context, 503, HistoryErrors.Unavailable, "History is unavailable.", "The recorder could not start or storage could not be read.");
    }

    // A fixed set of kinds: the metric label never carries request values.
    private static string QueryKind(HttpContext context)
    {
        var path = context.Request.Path.Value?.TrimEnd('/') ?? string.Empty;
        if (path.EndsWith("/signals/query", StringComparison.OrdinalIgnoreCase))
        {
            return "signals";
        }

        if (path.EndsWith("/reports/query", StringComparison.OrdinalIgnoreCase))
        {
            return "reports";
        }

        if (path.EndsWith("/recovery/query", StringComparison.OrdinalIgnoreCase))
        {
            return "recovery";
        }

        if (path.EndsWith("/export", StringComparison.OrdinalIgnoreCase))
        {
            return "export";
        }

        return path.Contains("/history/reports/", StringComparison.OrdinalIgnoreCase) ? "parent" : "availability";
    }

    // Exception messages may quote stored data, so only the type is logged.
    [LoggerMessage(Level = LogLevel.Warning, Message = "History read failed ({Failure})")]
    private static partial void LogReadFailure(ILogger logger, string failure);

    private static bool Utc(string? text, out DateTimeOffset result) =>
        UtcTimestamp.TryParse(text, out result) && (text!.EndsWith('Z') || text.EndsWith("+00:00", StringComparison.Ordinal));

    private static async Task<IResult> AvailabilityAsync(HttpContext context, TimeProvider time,
        IOptions<HistoryOptions> options, string? from, string? to, CancellationToken token)
    {
        var end = time.GetUtcNow();
        var start = end.AddMinutes(-options.Value.RetentionMinutes);
        if ((from is not null || to is not null) && (!Utc(from, out start) || !Utc(to, out end) || start >= end))
        {
            return InvalidInterval(context);
        }
        // The checkpoint never passes uncommitted receipts, so a client clock ahead of ours is safe.
        if (from != null)
        {
            await context.RequestServices.GetRequiredService<HistoryRuntime>().CheckpointAsync(token).ConfigureAwait(false);
        }
        return Results.Ok(await MetadataAsync(context, new(start, end), token).ConfigureAwait(false));
    }

    private static IResult InvalidInterval(HttpContext context) =>
        ApiProblems.Validation(context, "Provide UTC from and to with from strictly before to.");

    private static IHistoryStore Store(HttpContext context) => context.RequestServices.GetRequiredService<IHistoryStore>();
    private static HistoryPosition Position(StoragePosition position) => new(position.Lineage, position.Token);
    private static ReceiptRange Range(ReceiptInterval interval) => new(interval.From, interval.To);

    private static async Task<HistoryAvailability> MetadataAsync(HttpContext context, ReceiptInterval interval, CancellationToken token)
    {
        var runtime = context.RequestServices.GetRequiredService<HistoryRuntime>();
        // Ask on both sides of the read: evidence may be stored, or a write may fail, while it runs.
        var uncertain = runtime.Recorder!.IsUncertain(interval);
        var coverage = await Store(context).GetCoverageAsync(interval, token).ConfigureAwait(false);
        var status = runtime.Recorder.Status;
        var continuity = uncertain || runtime.Recorder.IsUncertain(interval) ? Continuity.Unknown : coverage.Status switch
        {
            CoverageStatus.Complete => Continuity.Complete,
            CoverageStatus.Partial => Continuity.Partial,
            _ => Continuity.Unknown
        };
        return new(Position(coverage.Boundary), status.Lag.TotalMilliseconds, runtime.Degraded,
            coverage.Available is null ? null : Range(coverage.Available),
            new(Range(coverage.Requested), continuity,
                [.. coverage.Gaps.Select(g => new HistoryGap(Range(g.Interval), g.Reason, g.Uncertain,
                    g.LostCount?.ToString(CultureInfo.InvariantCulture), g.ProviderId))],
                [.. coverage.Covered.Select(Range)]));
    }
}
